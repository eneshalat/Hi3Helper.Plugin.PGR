using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.Api;

namespace Hi3Helper.Plugin.PGR.Management;

internal partial class PgrGameInstaller
{
    private const int DownloadBufferSize = 16 * 1024;
    private const int HashBufferSize = 1024 * 1024;

    internal async Task DownloadFileWithResumeAsync(
        IReadOnlyList<string> cdnRoots,
        string relativeUrl,
        string destinationPath,
        long expectedSize,
        string? expectedMd5,
        KuroChunkInfo[]? chunkInfos,
        nint throttleContext,
        Action<long>? onBytesDelta,
        CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(cdnRoots);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedSize);

        if (cdnRoots.Count == 0)
        {
            throw new ArgumentException("At least one CDN root is required for file download.", nameof(cdnRoots));
        }

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempPartPath = destinationPath + PartialDownloadExtension;

        if (expectedSize == 0)
        {
            DeleteFileIfExists(tempPartPath);

            if (!string.IsNullOrWhiteSpace(expectedMd5) &&
                !string.Equals(expectedMd5.Trim(), EmptyFileMd5, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Manifest specifies 0-byte size for '{destinationPath}' but expected MD5 '{expectedMd5}' does not match empty-file MD5.");
            }

            WriteZeroByteFileAtomically(destinationPath);
            SharedStaticV1Ext.InvokePerFileProgress(0, 0);
            return;
        }

        if (File.Exists(tempPartPath))
        {
            long existingPartSize = new FileInfo(tempPartPath).Length;
            if (existingPartSize > expectedSize)
            {
                DeleteFileIfExists(tempPartPath);
            }
            else if (existingPartSize == expectedSize)
            {
                if (await VerifyDownloadedFileAsync(tempPartPath, expectedSize, expectedMd5, chunkInfos, token).ConfigureAwait(false))
                {
                    File.Move(tempPartPath, destinationPath, overwrite: true);
                    SharedStaticV1Ext.InvokePerFileProgress(expectedSize, expectedSize);
                    return;
                }

                DeleteFileIfExists(tempPartPath);
                onBytesDelta?.Invoke(-existingPartSize);
            }
        }

        Exception? lastException = null;

        foreach (string cdnRoot in cdnRoots)
        {
            token.ThrowIfCancellationRequested();

            Uri targetUri = KuroApiClient.BuildCdnUri(cdnRoot, relativeUrl);
            long fileDownloaded = 0;

            try
            {
                await using (var targetStream = new FileStream(
                    tempPartPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    long existingOffset = targetStream.Length;
                    if (existingOffset > expectedSize)
                    {
                        targetStream.SetLength(0);
                        existingOffset = 0;
                    }

                    targetStream.Seek(existingOffset, SeekOrigin.Begin);
                    fileDownloaded = existingOffset;
                    SharedStaticV1Ext.InvokePerFileProgress(fileDownloaded, expectedSize);

                    var options = new RetryableCopyToStreamTaskOptions
                    {
                        MaxBufferSize = DownloadBufferSize,
                        MaxRetryCount = 5,
                        MaxTimeoutSeconds = 10,
                        RetryDelaySeconds = 1,
                        IsDisposeTargetStream = false,
                        SpeedLimiterServiceContext = throttleContext
                    };

                    using RetryableCopyToStreamTask copyTask = RetryableCopyToStreamTask.CreateTask(
                        async (_, attemptToken) =>
                        {
                            long currentOffset = targetStream.Position;
                            return await OpenDownloadStreamAsync(
                                targetUri,
                                currentOffset,
                                targetStream,
                                rewoundOffset =>
                                {
                                    fileDownloaded = 0;
                                    SharedStaticV1Ext.InvokePerFileProgress(0, expectedSize);
                                    onBytesDelta?.Invoke(-rewoundOffset);
                                },
                                adjustedOffset =>
                                {
                                    long delta = adjustedOffset - fileDownloaded;
                                    fileDownloaded = adjustedOffset;
                                    SharedStaticV1Ext.InvokePerFileProgress(fileDownloaded, expectedSize);
                                    if (delta != 0)
                                    {
                                        onBytesDelta?.Invoke(delta);
                                    }
                                },
                                attemptToken).ConfigureAwait(false);
                        },
                        targetStream,
                        options);

                    await copyTask.StartTaskAsync(
                        read =>
                        {
                            fileDownloaded += read;
                            SharedStaticV1Ext.InvokePerFileProgress(fileDownloaded, expectedSize);
                            onBytesDelta?.Invoke(read);
                        },
                        token).ConfigureAwait(false);

                    await targetStream.FlushAsync(token).ConfigureAwait(false);
                }

                if (await VerifyDownloadedFileAsync(tempPartPath, expectedSize, expectedMd5, chunkInfos, token).ConfigureAwait(false))
                {
                    File.Move(tempPartPath, destinationPath, overwrite: true);
                    SharedStaticV1Ext.InvokePerFileProgress(expectedSize, expectedSize);
                    return;
                }

                long failedLength = File.Exists(tempPartPath) ? new FileInfo(tempPartPath).Length : fileDownloaded;
                DeleteFileIfExists(tempPartPath);
                if (failedLength > 0)
                {
                    onBytesDelta?.Invoke(-failedLength);
                }

                lastException = new InvalidDataException(
                    $"Downloaded file '{destinationPath}' from '{targetUri}' failed size or MD5 verification.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
            {
                lastException = ex;
            }
        }

        if (lastException is not null)
        {
            ExceptionDispatchInfo.Capture(lastException).Throw();
        }

        throw new HttpRequestException($"Failed to download '{relativeUrl}' from all CDN roots.");
    }

    internal static async Task<string> ComputeFileMd5HexAsync(string path, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            await using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
            }

            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<Stream> OpenDownloadStreamAsync(
        Uri targetUri,
        long currentOffset,
        FileStream targetStream,
        Action<long> onRewoundToZero,
        Action<long> onAdjustedOffset,
        CancellationToken token)
    {
        HttpClient client = GetDownloadHttpClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
        if (currentOffset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(currentOffset, null);
        }

        HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();

            if (currentOffset > 0)
            {
                targetStream.SetLength(0);
                targetStream.Position = 0;
                onRewoundToZero(currentOffset);

                using var freshRequest = new HttpRequestMessage(HttpMethod.Get, targetUri);
                response = await client
                    .SendAsync(freshRequest, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
            }
            else
            {
                throw new HttpRequestException(
                    $"Server returned HTTP 416 for '{targetUri}' with offset 0.",
                    null,
                    HttpStatusCode.RequestedRangeNotSatisfiable);
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            HttpStatusCode statusCode = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException(
                $"Download request failed with HTTP {(int)statusCode} for '{targetUri}'.",
                null,
                statusCode);
        }

        if (currentOffset > 0)
        {
            if (response.StatusCode == HttpStatusCode.OK)
            {
                targetStream.SetLength(0);
                targetStream.Position = 0;
                onRewoundToZero(currentOffset);
            }
            else if (response.StatusCode == HttpStatusCode.PartialContent &&
                     response.Content.Headers.ContentRange?.From is long rangeFrom &&
                     rangeFrom != currentOffset)
            {
                if (rangeFrom < 0 || rangeFrom > currentOffset)
                {
                    response.Dispose();
                    throw new HttpRequestException(
                        $"Server returned invalid Content-Range start {rangeFrom} for requested offset {currentOffset} at '{targetUri}'.",
                        null,
                        HttpStatusCode.PartialContent);
                }

                targetStream.SetLength(rangeFrom);
                targetStream.Position = rangeFrom;
                onAdjustedOffset(rangeFrom);
            }
        }

        Stream contentStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return new ResponseOwnedStream(response, contentStream);
    }

    private static async Task<bool> VerifyDownloadedFileAsync(
        string filePath,
        long expectedSize,
        string? expectedMd5,
        KuroChunkInfo[]? chunkInfos,
        CancellationToken token)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        var fi = new FileInfo(filePath);
        if (fi.Length != expectedSize)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedMd5))
        {
            string actualMd5 = await ComputeFileMd5HexAsync(filePath, token).ConfigureAwait(false);
            if (!string.Equals(actualMd5, expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else if (chunkInfos is not null && chunkInfos.Length > 0)
        {
            return await VerifyChunkMd5sAsync(filePath, expectedSize, chunkInfos, token).ConfigureAwait(false);
        }

        return true;
    }

    private static async Task<bool> VerifyChunkMd5sAsync(
        string filePath,
        long fileSize,
        KuroChunkInfo[] chunkInfos,
        CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

            foreach (KuroChunkInfo? chunk in chunkInfos)
            {
                if (chunk is null || string.IsNullOrWhiteSpace(chunk.Md5))
                {
                    continue;
                }

                if (chunk.End < chunk.Start || chunk.End >= (ulong)fileSize)
                {
                    return false;
                }

                long start = (long)chunk.Start;
                long remaining = (long)(chunk.End - chunk.Start + 1);
                fs.Seek(start, SeekOrigin.Begin);

                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return false;
                    }

                    hasher.AppendData(buffer, 0, read);
                    remaining -= read;
                }

                string actualChunkMd5 = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (!string.Equals(actualChunkMd5, chunk.Md5.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WriteZeroByteFileAtomically(string destinationPath)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        string baseDir = string.IsNullOrEmpty(dir) ? "." : dir;
        string tempPath = Path.Combine(baseDir, $"{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, []);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            DeleteFileIfExists(tempPath);
        }
    }

    private sealed class ResponseOwnedStream(HttpResponseMessage response, Stream innerStream) : Stream
    {
        private readonly HttpResponseMessage _response = response;
        private readonly Stream _innerStream = innerStream;

        public override bool CanRead => _innerStream.CanRead;
        public override bool CanSeek => _innerStream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _innerStream.Length;

        public override long Position
        {
            get => _innerStream.Position;
            set => _innerStream.Position = value;
        }

        public override void Flush() => _innerStream.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            _innerStream.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) =>
            _innerStream.Read(buffer);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _innerStream.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _innerStream.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) =>
            _innerStream.Seek(offset, origin);

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _innerStream.Dispose();
                _response.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _innerStream.DisposeAsync().ConfigureAwait(false);
            _response.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
