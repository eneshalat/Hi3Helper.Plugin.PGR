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
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR.Management;

internal partial class PgrGameInstaller
{
    private const int DownloadBufferSize = 81920;
    private const int HashBufferSize = 1024 * 1024;
    private const int ChunkMaxRetryCount = 5;

    internal TimeSpan ChunkAttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
    internal TimeSpan ChunkRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    private enum ChunkedDownloadOutcome
    {
        Completed,
        RangeNotSupported
    }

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
        EnsureActive();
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

        long creditedBytes = GetValidPartialDownloadLength(destinationPath, expectedSize);
        void SyncAggregateProgress(long targetFileBytes)
        {
            long clamped = Math.Clamp(targetFileBytes, 0L, expectedSize);
            long delta = clamped - creditedBytes;
            if (delta != 0)
            {
                creditedBytes = clamped;
                onBytesDelta?.Invoke(delta);
            }
        }

        if (File.Exists(tempPartPath))
        {
            long existingPartSize = new FileInfo(tempPartPath).Length;
            if (existingPartSize > expectedSize)
            {
                DeleteFileIfExists(tempPartPath);
                SyncAggregateProgress(0);
            }
            else if (existingPartSize == expectedSize)
            {
                if (await VerifyDownloadedFileAsync(tempPartPath, expectedSize, expectedMd5, chunkInfos, token).ConfigureAwait(false))
                {
                    File.Move(tempPartPath, destinationPath, overwrite: true);
                    SyncAggregateProgress(expectedSize);
                    SharedStaticV1Ext.InvokePerFileProgress(expectedSize, expectedSize);
                    return;
                }

                // Preserve .pgrdl if per-chunk MD5s exist so chunked resume can re-fetch only corrupt chunks.
                if (!HasPerChunkMd5(chunkInfos))
                {
                    DeleteFileIfExists(tempPartPath);
                    SyncAggregateProgress(0);
                }
            }
        }

        bool useChunked = HasValidContiguousChunks(chunkInfos, expectedSize);
        long[]? chunkTracked = useChunked ? InitializeChunkTrackedSizes(chunkInfos!, creditedBytes) : null;
        Exception? lastException = null;

        foreach (string cdnRoot in cdnRoots)
        {
            token.ThrowIfCancellationRequested();

            Uri primaryUri = KuroApiClient.BuildCdnUri(cdnRoot, relativeUrl);
            Uri[] candidateUris = KuroApiClient.TryCreateReEncodedUri(primaryUri, out Uri reEncodedUri)
                ? [primaryUri, reEncodedUri]
                : [primaryUri];

            foreach (Uri targetUri in candidateUris)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    bool fallbackToWholeFile = !useChunked;
                    if (useChunked)
                    {
                        ChunkedDownloadOutcome chunkOutcome = await DownloadChunkedFromUriAsync(
                            targetUri,
                            tempPartPath,
                            expectedSize,
                            chunkInfos!,
                            chunkTracked!,
                            throttleContext,
                            syncTarget => SyncAggregateProgress(syncTarget),
                            token).ConfigureAwait(false);

                        if (chunkOutcome == ChunkedDownloadOutcome.RangeNotSupported)
                        {
                            DeleteFileIfExists(tempPartPath);
                            SyncAggregateProgress(0);
                            Array.Clear(chunkTracked!);
                            fallbackToWholeFile = true;
                        }
                    }

                    if (fallbackToWholeFile)
                    {
                        await DownloadWholeFileFromUriAsync(
                            targetUri,
                            tempPartPath,
                            expectedSize,
                            throttleContext,
                            SyncAggregateProgress,
                            token).ConfigureAwait(false);
                    }

                    if (await VerifyDownloadedFileAsync(tempPartPath, expectedSize, expectedMd5, chunkInfos, token).ConfigureAwait(false))
                    {
                        File.Move(tempPartPath, destinationPath, overwrite: true);
                        SyncAggregateProgress(expectedSize);
                        SharedStaticV1Ext.InvokePerFileProgress(expectedSize, expectedSize);
                        return;
                    }

                    DeleteFileIfExists(tempPartPath);
                    SyncAggregateProgress(0);
                    if (chunkTracked is not null)
                    {
                        Array.Clear(chunkTracked);
                    }

                    lastException = new InvalidDataException(
                        $"Downloaded file '{destinationPath}' from '{targetUri}' failed size or MD5 verification.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    SyncAggregateProgress(GetValidPartialDownloadLength(destinationPath, expectedSize));
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
                {
                    lastException = ex;
                }
            }
        }

        SyncAggregateProgress(GetValidPartialDownloadLength(destinationPath, expectedSize));

        if (lastException is not null)
        {
            ExceptionDispatchInfo.Capture(lastException).Throw();
        }

        throw new HttpRequestException($"Failed to download '{relativeUrl}' from all CDN roots.");
    }

    private async Task DownloadWholeFileFromUriAsync(
        Uri targetUri,
        string tempPartPath,
        long expectedSize,
        nint throttleContext,
        Action<long> syncAggregateProgress,
        CancellationToken token)
    {
        long fileDownloaded = 0;
        long? expectedTransferLength = null;
        long attemptStartOffset = 0;

        await using var targetStream = new FileStream(
            tempPartPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: DownloadBufferSize,
            useAsync: true);

        long existingOffset = targetStream.Length;
        if (existingOffset > expectedSize)
        {
            targetStream.SetLength(0);
            existingOffset = 0;
            syncAggregateProgress(0);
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
                (Stream stream, long startOffset, long? transferLength) = await OpenDownloadStreamAsync(
                    targetUri,
                    currentOffset,
                    expectedSize,
                    targetStream,
                    () =>
                    {
                        fileDownloaded = 0;
                        SharedStaticV1Ext.InvokePerFileProgress(0, expectedSize);
                        syncAggregateProgress(0);
                    },
                    adjustedOffset =>
                    {
                        fileDownloaded = adjustedOffset;
                        SharedStaticV1Ext.InvokePerFileProgress(fileDownloaded, expectedSize);
                        syncAggregateProgress(adjustedOffset);
                    },
                    attemptToken).ConfigureAwait(false);

                attemptStartOffset = startOffset;
                expectedTransferLength = transferLength;
                return stream;
            },
            targetStream,
            options);

        await copyTask.StartTaskAsync(
            read =>
            {
                fileDownloaded += read;
                SharedStaticV1Ext.InvokePerFileProgress(fileDownloaded, expectedSize);
                syncAggregateProgress(fileDownloaded);
            },
            token).ConfigureAwait(false);

        await targetStream.FlushAsync(token).ConfigureAwait(false);

        if (expectedTransferLength.HasValue &&
            targetStream.Length - attemptStartOffset != expectedTransferLength.Value)
        {
            throw new InvalidDataException(
                $"Incomplete download response from '{targetUri}': expected {expectedTransferLength.Value} bytes from offset {attemptStartOffset}, got {targetStream.Length - attemptStartOffset}.");
        }
    }

    private async Task<ChunkedDownloadOutcome> DownloadChunkedFromUriAsync(
        Uri targetUri,
        string tempPartPath,
        long expectedSize,
        KuroChunkInfo[] chunkInfos,
        long[] chunkTracked,
        nint throttleContext,
        Action<long> syncAggregateProgress,
        CancellationToken token)
    {
        HttpClient client = GetDownloadHttpClient();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DownloadBufferSize);

        try
        {
            await using var fs = new FileStream(
                tempPartPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: DownloadBufferSize,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (fs.Length > expectedSize)
            {
                fs.SetLength(expectedSize);
            }

            long totalTracked = SumChunkTracked(chunkTracked);

            for (int chunkIdx = 0; chunkIdx < chunkInfos.Length; chunkIdx++)
            {
                token.ThrowIfCancellationRequested();

                KuroChunkInfo chunk = chunkInfos[chunkIdx];
                long start = (long)chunk.Start;
                long end = (long)chunk.End;
                long length = end - start + 1;
                long available = Math.Clamp(fs.Length - start, 0L, length);
                bool hasHash = !string.IsNullOrWhiteSpace(chunk.Md5);

                if (available == length &&
                    (!hasHash || await ChunkMatchesAsync(fs, start, length, chunk.Md5!, buffer, token).ConfigureAwait(false)))
                {
                    long delta = length - chunkTracked[chunkIdx];
                    if (delta != 0)
                    {
                        chunkTracked[chunkIdx] = length;
                        totalTracked += delta;
                        syncAggregateProgress(totalTracked);
                    }

                    SharedStaticV1Ext.InvokePerFileProgress(end + 1, expectedSize);
                    continue;
                }

                long chunkDownloaded = hasHash ? 0L : available;
                if (chunkTracked[chunkIdx] != chunkDownloaded)
                {
                    totalTracked += chunkDownloaded - chunkTracked[chunkIdx];
                    chunkTracked[chunkIdx] = chunkDownloaded;
                    syncAggregateProgress(totalTracked);
                }

                SharedStaticV1Ext.InvokePerFileProgress(start + chunkDownloaded, expectedSize);

                for (int attempt = 0; ; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    if (chunkDownloaded >= length)
                    {
                        if (hasHash && await ChunkMatchesAsync(fs, start, length, chunk.Md5!, buffer, token).ConfigureAwait(false))
                        {
                            break;
                        }

                        totalTracked -= chunkTracked[chunkIdx];
                        chunkTracked[chunkIdx] = 0;
                        chunkDownloaded = 0;
                        syncAggregateProgress(totalTracked);
                        SharedStaticV1Ext.InvokePerFileProgress(start, expectedSize);
                    }

                    long resume = chunkDownloaded;
                    bool md5Mismatch = false;

                    try
                    {
                        CancellationTokenSource attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        try
                        {
                            attemptCts.CancelAfter(ChunkAttemptTimeout);

                            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
                            request.Headers.Range = new RangeHeaderValue(start + resume, end);

                            using HttpResponseMessage response = await client
                                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token)
                                .ConfigureAwait(false);
                            attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);

                            if (response.StatusCode == HttpStatusCode.OK)
                            {
                                return ChunkedDownloadOutcome.RangeNotSupported;
                            }

                            if (response.StatusCode != HttpStatusCode.PartialContent)
                            {
                                attemptCts = RefreshAttemptTimeout(attemptCts, token);
                                string bodyPreview = await ReadBoundedErrorPreviewAsync(response, attemptCts.Token).ConfigureAwait(false);
                                attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                                token.ThrowIfCancellationRequested();

                                PgrLog.Warn(
                                    "Chunk GET failed HTTP {0} for '{1}' (range {2}-{3}). Body preview: {4}",
                                    (int)response.StatusCode,
                                    targetUri,
                                    start + resume,
                                    end,
                                    bodyPreview);

                                throw new HttpRequestException(
                                    $"Chunk download failed with HTTP {(int)response.StatusCode} for '{targetUri}' (bytes {start + resume}-{end}).",
                                    null,
                                    response.StatusCode);
                            }

                            ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
                            if (range is null ||
                                !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
                                range.From != start + resume ||
                                range.To != end ||
                                range.Length != expectedSize)
                            {
                                throw new InvalidDataException(
                                    $"Invalid Content-Range response for chunk {start + resume}-{end}/{expectedSize} from '{targetUri}'.");
                            }

                            attemptCts = RefreshAttemptTimeout(attemptCts, token);
                            await using Stream content = await response.Content.ReadAsStreamAsync(attemptCts.Token).ConfigureAwait(false);
                            attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);

                            fs.Position = start + resume;
                            long remaining = length - resume;

                            while (remaining > 0)
                            {
                                attemptCts = RefreshAttemptTimeout(attemptCts, token);
                                int toRead = (int)Math.Min(buffer.Length, remaining);
                                int read = await content.ReadAsync(buffer.AsMemory(0, toRead), attemptCts.Token).ConfigureAwait(false);
                                attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);

                                if (read == 0)
                                {
                                    throw new EndOfStreamException(
                                        $"Incomplete chunk response for {start + resume}-{end} from '{targetUri}'.");
                                }

                                await fs.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                                remaining -= read;
                                chunkDownloaded += read;
                                chunkTracked[chunkIdx] = chunkDownloaded;
                                totalTracked += read;
                                SharedStaticV1Ext.InvokePerFileProgress(start + chunkDownloaded, expectedSize);
                                syncAggregateProgress(totalTracked);
                                await SpeedLimiterService.AddBytesOrWaitAsync(throttleContext, read, token).ConfigureAwait(false);
                            }

                            attemptCts = RefreshAttemptTimeout(attemptCts, token);
                            int trailingRead = await content.ReadAsync(buffer.AsMemory(0, 1), attemptCts.Token).ConfigureAwait(false);
                            attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                            if (trailingRead != 0)
                            {
                                throw new InvalidDataException(
                                    $"Chunk response exceeded requested range {start + resume}-{end} from '{targetUri}'.");
                            }
                        }
                        finally
                        {
                            attemptCts.Dispose();
                        }

                        if (!hasHash || await ChunkMatchesAsync(fs, start, length, chunk.Md5!, buffer, token).ConfigureAwait(false))
                        {
                            break;
                        }

                        totalTracked -= chunkTracked[chunkIdx];
                        chunkTracked[chunkIdx] = 0;
                        chunkDownloaded = 0;
                        syncAggregateProgress(totalTracked);
                        SharedStaticV1Ext.InvokePerFileProgress(start, expectedSize);
                        md5Mismatch = true;

                        if (attempt >= ChunkMaxRetryCount)
                        {
                            throw new InvalidDataException($"Chunk MD5 mismatch for bytes {start}-{end} of '{targetUri}'.");
                        }

                        PgrLog.Warn(
                            "Chunk {0}/{1} attempt {2}/{3} failed MD5 check for bytes {4}-{5} of '{6}'; retrying.",
                            chunkIdx + 1,
                            chunkInfos.Length,
                            attempt + 1,
                            ChunkMaxRetryCount + 1,
                            start,
                            end,
                            targetUri);
                    }
                    catch (Exception ex) when (!md5Mismatch &&
                                               !token.IsCancellationRequested &&
                                               IsRetryableChunkException(ex) &&
                                               attempt < ChunkMaxRetryCount)
                    {
                        PgrLog.Warn(
                            ex,
                            "Chunk {0}/{1} attempt {2}/{3} failed for '{4}' (range {5}-{6}); retrying in {7}ms.",
                            chunkIdx + 1,
                            chunkInfos.Length,
                            attempt + 1,
                            ChunkMaxRetryCount + 1,
                            targetUri,
                            start + resume,
                            end,
                            (long)ChunkRetryDelay.TotalMilliseconds);
                    }

                    if (ChunkRetryDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(ChunkRetryDelay, token).ConfigureAwait(false);
                    }
                }
            }

            fs.SetLength(expectedSize);
            await fs.FlushAsync(token).ConfigureAwait(false);
            return ChunkedDownloadOutcome.Completed;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private CancellationTokenSource RefreshAttemptTimeout(CancellationTokenSource attemptCts, CancellationToken token)
    {
        if (attemptCts.IsCancellationRequested && !token.IsCancellationRequested)
        {
            CancellationTokenSource nextCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            attemptCts.Dispose();
            attemptCts = nextCts;
        }

        attemptCts.CancelAfter(ChunkAttemptTimeout);
        return attemptCts;
    }

    private static bool IsPermanentChunkHttpStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.Gone;

    private static bool IsRetryableChunkException(Exception ex) => ex switch
    {
        HttpRequestException httpEx => httpEx.StatusCode is not HttpStatusCode status || !IsPermanentChunkHttpStatus(status),
        IOException => true,
        OperationCanceledException => true,
        _ => false
    };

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

    private async Task<(Stream Stream, long StartOffset, long? ExpectedTransferLength)> OpenDownloadStreamAsync(
        Uri targetUri,
        long currentOffset,
        long expectedSize,
        FileStream targetStream,
        Action onRewoundToZero,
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
                onRewoundToZero();

                using var freshRequest = new HttpRequestMessage(HttpMethod.Get, targetUri);
                response = await client
                    .SendAsync(freshRequest, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                currentOffset = 0;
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
            string bodyPreview = await ReadBoundedErrorPreviewAsync(response, token).ConfigureAwait(false);
            response.Dispose();
            PgrLog.Warn("Download GET failed HTTP {0} for '{1}'. Body preview: {2}", (int)statusCode, targetUri, bodyPreview);
            throw new HttpRequestException(
                $"Download request failed with HTTP {(int)statusCode} for '{targetUri}'.",
                null,
                statusCode);
        }

        long actualStartOffset = currentOffset;
        long? expectedTransferLength;

        if (currentOffset == 0)
        {
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                response.Dispose();
                throw new InvalidDataException($"Unexpected 206 PartialContent response for full download '{targetUri}'.");
            }

            expectedTransferLength = response.Content.Headers.ContentLength;
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            targetStream.SetLength(0);
            targetStream.Position = 0;
            onRewoundToZero();
            actualStartOffset = 0;
            expectedTransferLength = response.Content.Headers.ContentLength;
        }
        else if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
            if (range is null ||
                !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
                range.From is not long rangeFrom ||
                range.To is not long rangeTo ||
                range.Length is not long rangeLength ||
                rangeFrom < 0 ||
                rangeFrom > currentOffset ||
                rangeFrom > rangeTo ||
                rangeTo != rangeLength - 1 ||
                (expectedSize > 0 && rangeLength != expectedSize))
            {
                response.Dispose();
                throw new InvalidDataException($"Server returned invalid Content-Range on resumed download '{targetUri}'.");
            }

            if (rangeFrom != currentOffset)
            {
                targetStream.SetLength(rangeFrom);
                targetStream.Position = rangeFrom;
                onAdjustedOffset(rangeFrom);
                actualStartOffset = rangeFrom;
            }

            expectedTransferLength = rangeLength - actualStartOffset;
        }
        else
        {
            expectedTransferLength = response.Content.Headers.ContentLength;
        }

        Stream contentStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return (new ResponseOwnedStream(response, contentStream), actualStartOffset, expectedTransferLength);
    }

    private static bool HasValidContiguousChunks(KuroChunkInfo[]? chunkInfos, long expectedSize)
    {
        if (chunkInfos is null || chunkInfos.Length == 0 || expectedSize <= 0)
        {
            return false;
        }

        long expectedStart = 0;
        foreach (KuroChunkInfo? chunk in chunkInfos)
        {
            if (chunk is null ||
                chunk.Start != (ulong)expectedStart ||
                chunk.End < chunk.Start ||
                chunk.End >= (ulong)long.MaxValue)
            {
                return false;
            }

            expectedStart = checked((long)chunk.End + 1);
        }

        return expectedStart == expectedSize;
    }

    private static long[] InitializeChunkTrackedSizes(KuroChunkInfo[] chunkInfos, long preSeededBytes)
    {
        var tracked = new long[chunkInfos.Length];
        for (int i = 0; i < chunkInfos.Length; i++)
        {
            long start = (long)chunkInfos[i].Start;
            long length = (long)(chunkInfos[i].End - chunkInfos[i].Start + 1);
            tracked[i] = Math.Clamp(preSeededBytes - start, 0L, length);
        }

        return tracked;
    }

    private static long SumChunkTracked(long[] chunkTracked)
    {
        long sum = 0;
        foreach (long v in chunkTracked)
        {
            sum += v;
        }

        return sum;
    }

    private static bool HasPerChunkMd5(KuroChunkInfo[]? chunkInfos)
    {
        if (chunkInfos is null || chunkInfos.Length == 0)
        {
            return false;
        }

        foreach (KuroChunkInfo? chunk in chunkInfos)
        {
            if (chunk is null || string.IsNullOrWhiteSpace(chunk.Md5))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> ChunkMatchesAsync(
        FileStream stream,
        long start,
        long length,
        string expectedMd5,
        byte[] buffer,
        CancellationToken token)
    {
        stream.Position = start;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long remaining = length;

        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            hasher.AppendData(buffer, 0, read);
            remaining -= read;
        }

        string actual = Convert.ToHexStringLower(hasher.GetHashAndReset());
        return string.Equals(actual, expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ReadBoundedErrorPreviewAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] buf = new byte[512];
            int totalRead = 0;
            while (totalRead < buf.Length)
            {
                int read = await stream.ReadAsync(buf.AsMemory(totalRead, buf.Length - totalRead), token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead == 0)
            {
                return string.Empty;
            }

            string text = System.Text.Encoding.UTF8.GetString(buf, 0, totalRead).Trim();
            return text.Length > 200 ? text[..200] + "..." : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return string.Empty;
        }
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
