using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SharpHPatchZ;
using SharpHPatchZ.Header;
using SharpHPatchZ.Header.Metadata;

namespace Hi3Helper.Plugin.PGR.Utils;

internal readonly record struct DiffOldSizeInfo(long DiffOldSize, long SameFilePairSize)
{
    public long TotalOldSize => DiffOldSize + SameFilePairSize;
}

internal static unsafe class HPatchZNative
{
    private static readonly string[] SourceMismatchMarkers =
    [
        "HDIFF_PatchInputSizeMismatched",
        "HDIFF_PatchInputFilesMismatched",
        "HDIFF_PatchKuroInputFileSizeMismatched",
        "HDIFF_PatchInputPathNotExist",
        "Input file size",
        "Input path does not exist",
        "reference input",
        "reference output",
        "checksum",
        "hash"
    ];

    public static long GetExpectedOldSize(string diffFilePath) =>
        GetExpectedOldSizeInfo(diffFilePath).DiffOldSize;

    public static DiffOldSizeInfo GetExpectedOldSizeInfo(string diffFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diffFilePath);
        if (!File.Exists(diffFilePath))
        {
            throw new FileNotFoundException($"Diff file does not exist: '{diffFilePath}'.", diffFilePath);
        }

        HDiffInfo info = OpenDiffInfoAuto(diffFilePath);
        try
        {
            if (info.MagicType == HDiffMagic.HDiff19 &&
                HPatch.TryGetDirectoryPatchMetadata(ref info, out DirectoryPatchMetadata dirMeta) &&
                dirMeta.IsInitialized &&
                !dirMeta.IsDisposed &&
                dirMeta.InputPathCountSizeInfoP is not null &&
                dirMeta.SameFilePathCountSizeInfoP is not null)
            {
                return new DiffOldSizeInfo(
                    dirMeta.InputPathCountSizeInfoP->Size,
                    dirMeta.SameFilePathCountSizeInfoP->Size);
            }

            if (HPatch.TryGetPatchMetadata(ref info, out PatchMetadata patchMeta) &&
                patchMeta.IsInitialized &&
                !patchMeta.IsDisposed)
            {
                return new DiffOldSizeInfo(patchMeta.DiffOldSize, 0L);
            }

            throw new InvalidDataException($"Unable to read diff size metadata from '{diffFilePath}'.");
        }
        finally
        {
            DisposeDiffInfoSafe(ref info);
        }
    }

    public static bool IsDirectoryDiff(string diffFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diffFilePath);
        if (!File.Exists(diffFilePath))
        {
            throw new FileNotFoundException($"Diff file does not exist: '{diffFilePath}'.", diffFilePath);
        }

        Span<byte> header = stackalloc byte[16];
        using var fs = new FileStream(diffFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        int read = fs.Read(header);
        if (read < 7)
        {
            throw new InvalidDataException($"Diff file '{diffFilePath}' is too small to contain an HDiff header.");
        }

        return header[..read].StartsWith("HDIFF19"u8);
    }

    public static bool IsLikelySourceDataMismatch(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var pending = new Stack<Exception>();
        pending.Push(ex);

        while (pending.Count > 0)
        {
            Exception current = pending.Pop();
            if (current is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }

            string message = current.Message;
            if (!string.IsNullOrEmpty(message))
            {
                foreach (string marker in SourceMismatchMarkers)
                {
                    if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (current is AggregateException agg)
            {
                foreach (Exception inner in agg.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return false;
    }

    public static void ApplyPatch(
        string sourceFilePath,
        string diffFilePath,
        string outputFilePath,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(diffFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        token.ThrowIfCancellationRequested();

        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException($"Source file does not exist: '{sourceFilePath}'.", sourceFilePath);
        }

        if (!File.Exists(diffFilePath))
        {
            throw new FileNotFoundException($"Diff file does not exist: '{diffFilePath}'.", diffFilePath);
        }

        string? outputParent = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrEmpty(outputParent))
        {
            Directory.CreateDirectory(outputParent);
        }

        HDiffInfo info = CreateInstanceSafe(diffFilePath, new InitializeOptions());
        try
        {
            ExecutePatchWithBoundedStreams(in info, diffFilePath, sourceFilePath, outputFilePath, writeBytesDelegate: null, token);
        }
        finally
        {
            DisposeDiffInfoSafe(ref info);
        }
    }

    public static void ApplyDirPatch(
        string sourceDir,
        string diffFilePath,
        string outputDir,
        Action<long>? writeBytesDelegate = null,
        CancellationToken token = default) =>
        ApplyDirPatch(sourceDir, diffFilePath, outputDir, writeBytesDelegate, onPathSecurityViolation: null, token);

    public static void ApplyDirPatch(
        string sourceDir,
        string diffFilePath,
        string outputDir,
        Action<long>? writeBytesDelegate,
        Action? onPathSecurityViolation,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(diffFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);
        token.ThrowIfCancellationRequested();

        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"Source directory does not exist: '{sourceDir}'.");
        }

        if (!File.Exists(diffFilePath))
        {
            throw new FileNotFoundException($"Diff file does not exist: '{diffFilePath}'.", diffFilePath);
        }

        HDiffInfo info = CreateInstanceSafe(diffFilePath, new InitializeOptions { IsKuroGamesHDiff = true });
        try
        {
            ValidateDirectoryPatchPaths(in info, diffFilePath, onPathSecurityViolation);
            Directory.CreateDirectory(outputDir);
            ExecutePatchWithBoundedStreams(in info, diffFilePath, sourceDir, outputDir, writeBytesDelegate, token);
        }
        finally
        {
            DisposeDiffInfoSafe(ref info);
        }
    }

    public static void ValidateDirectoryPatchPaths(
        in HDiffInfo info,
        string diffFilePath,
        Action? onPathSecurityViolation = null)
    {
        HDiffInfo mutableInfo = info;
        if (mutableInfo.MagicType != HDiffMagic.HDiff19)
        {
            return;
        }

        if (!HPatch.TryGetDirectoryPatchMetadata(ref mutableInfo, out DirectoryPatchMetadata dirMeta) ||
            !dirMeta.IsInitialized ||
            dirMeta.IsDisposed)
        {
            throw new InvalidDataException($"Directory diff '{diffFilePath}' does not contain valid directory metadata.");
        }

        int expectedInputCount = dirMeta.InputPathCountSizeInfoP is not null ? dirMeta.InputPathCountSizeInfoP->Count : 0;
        int expectedOutputCount = dirMeta.OutputPathCountSizeInfoP is not null ? dirMeta.OutputPathCountSizeInfoP->Count : 0;

        int inputCount = ValidatePathArray(dirMeta.InputPathListP, expectedInputCount, "input", diffFilePath, onPathSecurityViolation);
        int outputCount = ValidatePathArray(dirMeta.OutputPathListP, expectedOutputCount, "output", diffFilePath, onPathSecurityViolation);

        if (dirMeta.SameFilePathCountSizeInfoP is not null && dirMeta.SameFilePathCountSizeInfoP->Count > 0)
        {
            int sameCount = dirMeta.SameFilePathCountSizeInfoP->Count;
            if (dirMeta.SameFilePathIndexPairP is null)
            {
                onPathSecurityViolation?.Invoke();
                throw new InvalidDataException(
                    $"Directory diff '{diffFilePath}' declares {sameCount} SameFilePair entries with null index table.");
            }

            Span<Utf16UnmanagedString> inputSpan = dirMeta.InputPathListP is not null
                ? HPatch.TryGetUnmanagedArraySpan(dirMeta.InputPathListP)
                : Span<Utf16UnmanagedString>.Empty;
            Span<Utf16UnmanagedString> outputSpan = dirMeta.OutputPathListP is not null
                ? HPatch.TryGetUnmanagedArraySpan(dirMeta.OutputPathListP)
                : Span<Utf16UnmanagedString>.Empty;

            for (int i = 0; i < sameCount; i++)
            {
                FileIndexPair pair = dirMeta.SameFilePathIndexPairP[i];
                if ((uint)pair.OldIndex >= (uint)inputCount || (uint)pair.NewIndex >= (uint)outputCount)
                {
                    onPathSecurityViolation?.Invoke();
                    throw new InvalidDataException(
                        $"Directory diff '{diffFilePath}' contains out-of-range SameFilePair indices ({pair.OldIndex}, {pair.NewIndex}).");
                }

                ValidateSingleEntry(inputSpan[pair.OldIndex].ToString(), "same-file input", diffFilePath, onPathSecurityViolation);
                ValidateSingleEntry(outputSpan[pair.NewIndex].ToString(), "same-file output", diffFilePath, onPathSecurityViolation);
            }
        }
    }

    private static int ValidatePathArray(
        UnmanagedArray<Utf16UnmanagedString>* pathListP,
        int expectedCount,
        string kind,
        string diffFilePath,
        Action? onPathSecurityViolation)
    {
        if (pathListP is null)
        {
            if (expectedCount > 0)
            {
                onPathSecurityViolation?.Invoke();
                throw new InvalidDataException(
                    $"Directory diff '{diffFilePath}' declares {expectedCount} {kind} paths with null path list.");
            }

            return 0;
        }

        if (!pathListP->IsInitialized || pathListP->IsDisposed)
        {
            onPathSecurityViolation?.Invoke();
            throw new InvalidDataException(
                $"Directory diff '{diffFilePath}' exposed uninitialized or disposed {kind} path list.");
        }

        Span<Utf16UnmanagedString> paths = HPatch.TryGetUnmanagedArraySpan(pathListP);
        if (paths.Length < expectedCount)
        {
            onPathSecurityViolation?.Invoke();
            throw new InvalidDataException(
                $"Directory diff '{diffFilePath}' {kind} path count mismatch ({paths.Length} < {expectedCount}).");
        }

        for (int i = 0; i < paths.Length; i++)
        {
            if (!paths[i].IsInitialized || paths[i].IsDisposed)
            {
                onPathSecurityViolation?.Invoke();
                throw new InvalidDataException(
                    $"Directory diff '{diffFilePath}' contains uninitialized or disposed {kind} path entry at index {i}.");
            }

            ValidateSingleEntry(paths[i].ToString(), kind, diffFilePath, onPathSecurityViolation);
        }

        return paths.Length;
    }

    private static void ValidateSingleEntry(
        string rawPath,
        string kind,
        string diffFilePath,
        Action? onPathSecurityViolation)
    {
        try
        {
            _ = SafePathValidator.NormalizeRelativeKey(rawPath);
        }
        catch (InvalidDataException ex)
        {
            onPathSecurityViolation?.Invoke();
            throw new InvalidDataException(
                $"Directory diff '{diffFilePath}' contains unsafe {kind} path '{rawPath}'.",
                ex);
        }
    }

    public static IReadOnlyList<PatchSectionStream> CreateSectionStreams(HDiffInfo info, string diffFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diffFilePath);

        if (!HPatch.TryGetPatchMetadata(ref info, out PatchMetadata metadata) ||
            !metadata.IsInitialized ||
            metadata.IsDisposed ||
            metadata.CoverDataSizeP is null ||
            metadata.RleControlDataSizeP is null ||
            metadata.RleCodeDataSizeP is null ||
            metadata.NewDiffDataSizeP is null)
        {
            throw new InvalidDataException($"Diff file '{diffFilePath}' does not expose valid patch section metadata.");
        }

        ChunkSizeInfo coverInfo = *metadata.CoverDataSizeP;
        ChunkSizeInfo rleCtrlInfo = *metadata.RleControlDataSizeP;
        ChunkSizeInfo rleCodeInfo = *metadata.RleCodeDataSizeP;
        ChunkSizeInfo newDataInfo = *metadata.NewDiffDataSizeP;

        long coverLength = GetEncodedSectionLength(coverInfo);
        long rleCtrlLength = GetEncodedSectionLength(rleCtrlInfo);
        long rleCodeLength = GetEncodedSectionLength(rleCodeInfo);
        long newDataLength = GetEncodedSectionLength(newDataInfo);

        long coverOffset = metadata.DiffDataOffset;
        long rleCtrlOffset = coverOffset + coverLength;
        long rleCodeOffset = rleCtrlOffset + rleCtrlLength;
        long newDataOffset = rleCodeOffset + rleCodeLength;

        var streams = new PatchSectionStream[4];
        try
        {
            streams[0] = new PatchSectionStream(diffFilePath, coverOffset, coverLength);
            streams[1] = new PatchSectionStream(diffFilePath, rleCtrlOffset, rleCtrlLength);
            streams[2] = new PatchSectionStream(diffFilePath, rleCodeOffset, rleCodeLength);
            streams[3] = new PatchSectionStream(diffFilePath, newDataOffset, newDataLength);
            return streams;
        }
        catch
        {
            foreach (PatchSectionStream? stream in streams)
            {
                stream?.Dispose();
            }

            throw;
        }
    }

    private static void ExecutePatchWithBoundedStreams(
        in HDiffInfo info,
        string diffFilePath,
        string sourcePath,
        string outputPath,
        Action<long>? writeBytesDelegate,
        CancellationToken token)
    {
        IReadOnlyList<PatchSectionStream> sectionStreams = CreateSectionStreams(info, diffFilePath);
        bool[] consumed = new bool[sectionStreams.Count];
        int nextExpectedIndex = 0;

        (Stream stream, bool leaveOpen) CreateSectionStream(long position)
        {
            if (nextExpectedIndex < sectionStreams.Count &&
                !consumed[nextExpectedIndex] &&
                sectionStreams[nextExpectedIndex].SectionOffset == position)
            {
                consumed[nextExpectedIndex] = true;
                PatchSectionStream stream = sectionStreams[nextExpectedIndex];
                nextExpectedIndex++;
                return (stream, false);
            }

            for (int i = 0; i < sectionStreams.Count; i++)
            {
                if (!consumed[i] && sectionStreams[i].SectionOffset == position)
                {
                    consumed[i] = true;
                    return (sectionStreams[i], false);
                }
            }

            foreach (PatchSectionStream existing in sectionStreams)
            {
                if (existing.SectionOffset == position && existing.SectionLength > 0)
                {
                    return (new PatchSectionStream(diffFilePath, existing.SectionOffset, existing.SectionLength), false);
                }
            }

            throw new InvalidDataException(
                $"SharpHPatchZ requested unexpected diff section offset {position} for '{diffFilePath}'.");
        }

        ProcessedBytesCallback? callback = writeBytesDelegate is null
            ? null
            : (_, _, written) =>
            {
                if (written > 0)
                {
                    writeBytesDelegate(written);
                }
            };

        try
        {
            PatchResult result = HPatch.Patch(
                info,
                CreateSectionStream,
                sourcePath,
                outputPath,
                options: PatchOptions.Default,
                progressCallback: callback,
                token: token);

            if (!result.IsSuccessful)
            {
                throw result.Exception ?? new InvalidDataException($"SharpHPatchZ failed while applying '{diffFilePath}'.");
            }
        }
        finally
        {
            for (int i = 0; i < sectionStreams.Count; i++)
            {
                if (!consumed[i])
                {
                    sectionStreams[i].Dispose();
                }
            }
        }
    }

    private static HDiffInfo OpenDiffInfoAuto(string diffFilePath)
    {
        if (IsDirectoryDiff(diffFilePath))
        {
            try
            {
                return CreateInstanceSafe(diffFilePath, new InitializeOptions { IsKuroGamesHDiff = true });
            }
            catch (InvalidDataException)
            {
                return CreateInstanceSafe(diffFilePath, new InitializeOptions());
            }
        }

        return CreateInstanceSafe(diffFilePath, new InitializeOptions());
    }

    // SharpHPatchZ 3.1.0 allocates PatchMetadata/DirectoryPatchMetadata via NativeMemory.Alloc (unzeroed)
    // before calling Init(), which returns early if a recycled block still has IsDisposed/IsInitialized set.
    // Quarantine poisoned blocks briefly while retrying so a clean heap block is obtained.
    private static HDiffInfo CreateInstanceSafe(string diffFilePath, InitializeOptions options)
    {
        const int maxAttempts = 8;
        var quarantinedAllocations = new List<nint>();
        NullReferenceException? lastNre = null;

        try
        {
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    HDiffInfo info = HPatch.CreateInstance(diffFilePath, options);
                    if (IsDiffInfoValid(ref info))
                    {
                        return info;
                    }

                    // Do not dispose an uninitialized/poisoned struct that may hold stale pointers;
                    // bump heap allocation before retrying.
                }
                catch (NullReferenceException ex)
                {
                    lastNre = ex;
                }
                catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException)
                {
                    throw new InvalidDataException(
                        $"Malformed HDiff metadata in '{diffFilePath}'.",
                        ex);
                }

                // Allocate and zero small unmanaged blocks to advance past any recycled dirty heap slot.
                quarantinedAllocations.Add((nint)NativeMemory.AllocZeroed((nuint)sizeof(PatchMetadata)));
                quarantinedAllocations.Add((nint)NativeMemory.AllocZeroed((nuint)sizeof(DirectoryPatchMetadata)));
                quarantinedAllocations.Add((nint)NativeMemory.AllocZeroed((nuint)sizeof(UnmanagedArray<Utf16UnmanagedString>)));
            }

            throw new InvalidDataException(
                $"Failed to initialize valid HDiff metadata for '{diffFilePath}' after {maxAttempts} attempts.",
                lastNre);
        }
        finally
        {
            foreach (nint ptr in quarantinedAllocations)
            {
                NativeMemory.Free((void*)ptr);
            }
        }
    }

    private static void DisposeDiffInfoSafe(ref HDiffInfo info)
    {
        if (info.MetadataP is not null)
        {
            if (info.MagicType == HDiffMagic.HDiff19)
            {
                var dm = (DirectoryPatchMetadata*)info.MetadataP;
                if (dm->PatchMetadataP is not null)
                {
                    PatchMetadata* innerPm = dm->PatchMetadataP;
                    innerPm->Dispose();
                    NativeMemory.Clear(innerPm, (nuint)sizeof(PatchMetadata));
                    NativeMemory.Free(innerPm);
                    dm->PatchMetadataP = null;
                }

                dm->Dispose();
                NativeMemory.Clear(dm, (nuint)sizeof(DirectoryPatchMetadata));
                NativeMemory.Free(dm);
                info.MetadataP = null;
            }
            else if (info.MagicType == HDiffMagic.HDiff13)
            {
                var pm = (PatchMetadata*)info.MetadataP;
                pm->Dispose();
                NativeMemory.Clear(pm, (nuint)sizeof(PatchMetadata));
                NativeMemory.Free(pm);
                info.MetadataP = null;
            }
        }

        info.Dispose();
    }

    private static bool IsDiffInfoValid(ref HDiffInfo info)
    {
        if (info.MetadataP is null)
        {
            return false;
        }

        if (!HPatch.TryGetPatchMetadata(ref info, out PatchMetadata pm) ||
            !pm.IsInitialized ||
            pm.IsDisposed ||
            pm.CoverDataSizeP is null ||
            pm.RleControlDataSizeP is null ||
            pm.RleCodeDataSizeP is null ||
            pm.NewDiffDataSizeP is null)
        {
            return false;
        }

        if (info.MagicType == HDiffMagic.HDiff19)
        {
            if (!HPatch.TryGetDirectoryPatchMetadata(ref info, out DirectoryPatchMetadata dm) ||
                !dm.IsInitialized ||
                dm.IsDisposed ||
                dm.InputPathCountSizeInfoP is null ||
                dm.OutputPathCountSizeInfoP is null ||
                dm.SameFilePathCountSizeInfoP is null)
            {
                return false;
            }

            if (dm.InputPathCountSizeInfoP->Count > 0 &&
                !IsPathListValid(dm.InputPathListP, dm.InputPathCountSizeInfoP->Count))
            {
                return false;
            }

            if (dm.OutputPathCountSizeInfoP->Count > 0 &&
                !IsPathListValid(dm.OutputPathListP, dm.OutputPathCountSizeInfoP->Count))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPathListValid(UnmanagedArray<Utf16UnmanagedString>* listP, int expectedCount)
    {
        if (listP is null || !listP->IsInitialized || listP->IsDisposed || listP->Length < expectedCount)
        {
            return false;
        }

        Span<Utf16UnmanagedString> span = HPatch.TryGetUnmanagedArraySpan(listP);
        if (span.Length < expectedCount)
        {
            return false;
        }

        for (int i = 0; i < span.Length; i++)
        {
            if (!span[i].IsInitialized || span[i].IsDisposed)
            {
                return false;
            }
        }

        return true;
    }

    private static long GetEncodedSectionLength(ChunkSizeInfo info) =>
        info.CompressedSize > 0 ? info.CompressedSize : info.Size;

    internal sealed class PatchSectionStream : Stream
    {
        private readonly FileStream _innerStream;
        private long _position;

        public long SectionOffset { get; }
        public long SectionLength { get; }

        public PatchSectionStream(string diffFilePath, long sectionOffset, long sectionLength)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(diffFilePath);
            ArgumentOutOfRangeException.ThrowIfNegative(sectionOffset);
            ArgumentOutOfRangeException.ThrowIfNegative(sectionLength);

            SectionOffset = sectionOffset;
            SectionLength = sectionLength;

            _innerStream = new FileStream(
                diffFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            try
            {
                if (sectionOffset > _innerStream.Length)
                {
                    throw new EndOfStreamException(
                        $"Section offset {sectionOffset} exceeds diff file length {_innerStream.Length} for '{diffFilePath}'.");
                }

                _innerStream.Seek(sectionOffset, SeekOrigin.Begin);
            }
            catch
            {
                _innerStream.Dispose();
                throw;
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => SectionLength;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);

            long remaining = SectionLength - _position;
            if (remaining <= 0 || count == 0)
            {
                return 0;
            }

            int toRead = (int)Math.Min(count, remaining);
            int bytesRead = _innerStream.Read(buffer, offset, toRead);
            _position += bytesRead;
            return bytesRead;
        }

        public override int Read(Span<byte> buffer)
        {
            long remaining = SectionLength - _position;
            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int bytesRead = _innerStream.Read(buffer[..toRead]);
            _position += bytesRead;
            return bytesRead;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);

            long remaining = SectionLength - _position;
            if (remaining <= 0 || count == 0)
            {
                return 0;
            }

            int toRead = (int)Math.Min(count, remaining);
            int bytesRead = await _innerStream.ReadAsync(buffer.AsMemory(offset, toRead), cancellationToken).ConfigureAwait(false);
            _position += bytesRead;
            return bytesRead;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            long remaining = SectionLength - _position;
            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int bytesRead = await _innerStream.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _position += bytesRead;
            return bytesRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => SectionLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0 || target > SectionLength)
            {
                throw new IOException($"Cannot seek to position {target} outside bounded section [0, {SectionLength}].");
            }

            _innerStream.Seek(SectionOffset + target, SeekOrigin.Begin);
            _position = target;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _innerStream.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _innerStream.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
