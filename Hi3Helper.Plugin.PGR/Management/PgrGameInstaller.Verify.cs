using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR.Management;

internal sealed class VerifyAndRepairResult
{
    public int TotalFilesChecked { get; init; }
    public int CacheHits { get; init; }
    public int DiskHashesComputed { get; init; }
    public int MissingOrCorruptedFiles { get; init; }
    public int RepairedFiles { get; init; }
    public int RemovedStaleFiles { get; init; }
}

internal partial class PgrGameInstaller
{
    internal async Task<VerifyAndRepairResult> VerifyAndRepairAsync(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        bool repairCorrupted,
        CancellationToken token)
    {
        EnsureActive();

        string installDir = EnsureAndGetGamePath();
        ReportProgressState(progressStateDelegate, InstallProgressState.Preparing);

        await InitAsync(token).ConfigureAwait(false);

        (IReadOnlyList<string> cdnRoots, string basePath, List<ValidatedResourceItem> items) =
            await LoadAndValidateChannelResourcesAsync(installDir, preload: false, token).ConfigureAwait(false);

        IReadOnlyCollection<string> previouslyTrackedKeys = _hashCache.GetAllTrackedKeys();
        var manifestKeySet = new HashSet<string>(items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (ValidatedResourceItem item in items)
        {
            manifestKeySet.Add(item.RelativeKey);
        }

        long totalBytes = SumEntrySizes(items);
        int totalCount = items.Count;
        long verifiedBytes = 0;
        int verifiedCount = 0;
        int cacheHits = 0;
        int diskHashesComputed = 0;

        var missingOrCorrupted = new ConcurrentBag<ValidatedResourceItem>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = token
        };

        ReportProgressState(progressStateDelegate, InstallProgressState.Verify);

        await Parallel.ForEachAsync(items, parallelOptions, async (item, ct) =>
        {
            long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);

            if (!File.Exists(item.FullPath))
            {
                _hashCache.Remove(item.RelativeKey);
                missingOrCorrupted.Add(item);
                AdvanceVerifyProgress(expectedSize);
                return;
            }

            var fi = new FileInfo(item.FullPath);
            long actualSize = fi.Length;
            long mtimeTicks = fi.LastWriteTimeUtc.Ticks;

            if (actualSize != expectedSize)
            {
                _hashCache.Remove(item.RelativeKey);
                missingOrCorrupted.Add(item);
                AdvanceVerifyProgress(expectedSize);
                return;
            }

            if (expectedSize == 0)
            {
                if (!string.IsNullOrWhiteSpace(item.Entry.Md5) &&
                    !string.Equals(item.Entry.Md5.Trim(), EmptyFileMd5, StringComparison.OrdinalIgnoreCase))
                {
                    _hashCache.Remove(item.RelativeKey);
                    missingOrCorrupted.Add(item);
                }
                else
                {
                    _hashCache.SetVerifiedMd5(item.RelativeKey, 0, mtimeTicks, EmptyFileMd5);
                }

                AdvanceVerifyProgress(0);
                return;
            }

            if (_hashCache.TryGetVerifiedMd5(item.RelativeKey, actualSize, mtimeTicks, out string cachedMd5) &&
                (string.IsNullOrWhiteSpace(item.Entry.Md5) ||
                 string.Equals(cachedMd5, item.Entry.Md5.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                Interlocked.Increment(ref cacheHits);
                AdvanceVerifyProgress(expectedSize);
                return;
            }

            string computedMd5 = await ComputeFileMd5HexAsync(item.FullPath, ct).ConfigureAwait(false);
            Interlocked.Increment(ref diskHashesComputed);

            if (string.IsNullOrWhiteSpace(item.Entry.Md5) ||
                string.Equals(computedMd5, item.Entry.Md5.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _hashCache.SetVerifiedMd5(item.RelativeKey, actualSize, mtimeTicks, computedMd5);
            }
            else
            {
                _hashCache.Remove(item.RelativeKey);
                missingOrCorrupted.Add(item);
            }

            AdvanceVerifyProgress(expectedSize);
        }).ConfigureAwait(false);

        int removedStaleFiles = 0;
        int repairedFiles = 0;
        List<ValidatedResourceItem> repairList = [.. missingOrCorrupted];

        if (repairCorrupted)
        {
            foreach (string staleKey in previouslyTrackedKeys)
            {
                token.ThrowIfCancellationRequested();

                if (manifestKeySet.Contains(staleKey))
                {
                    continue;
                }

                if (!SafePathValidator.TryResolveSafePath(installDir, staleKey, out string staleFullPath))
                {
                    _hashCache.Remove(staleKey);
                    continue;
                }

                if (File.Exists(staleFullPath))
                {
                    File.Delete(staleFullPath);
                    removedStaleFiles++;
                }

                DeleteFileIfExists(staleFullPath + PartialDownloadExtension);
                PruneEmptyParentDirectories(staleFullPath, installDir);
                _hashCache.Remove(staleKey);
            }

            if (repairList.Count > 0)
            {
                Directory.CreateDirectory(installDir);
                ReportProgressState(progressStateDelegate, InstallProgressState.Download);

                long repairTotalBytes = 0;
                long repairedBytes = 0;
                foreach (ValidatedResourceItem item in repairList)
                {
                    long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);
                    repairTotalBytes += expectedSize;
                    repairedBytes += GetValidPartialDownloadLength(item.FullPath, expectedSize);
                }

                int repairedCount = 0;

                nint throttleContext = SpeedLimiterService.CreateServiceContext();
                try
                {
                    var repairParallelOptions = new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
                        CancellationToken = token
                    };

                    async Task RepairOneAsync(
                        ValidatedResourceItem item,
                        ConcurrentBag<(ValidatedResourceItem Item, Exception Error)> failures,
                        CancellationToken ct)
                    {
                        long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);
                        string relativeUrl = ResolveEntryRelativeUrl(basePath, item.RelativeKey, item.Entry.FromFolder);

                        try
                        {
                            await DownloadFileWithResumeAsync(
                                cdnRoots,
                                relativeUrl,
                                item.FullPath,
                                expectedSize,
                                item.Entry.Md5,
                                item.Entry.ChunkInfos,
                                throttleContext,
                                delta =>
                                {
                                    long current = Math.Clamp(Interlocked.Add(ref repairedBytes, delta), 0L, repairTotalBytes);
                                    ReportProgress(progressDelegate, current, repairTotalBytes, Volatile.Read(ref repairedCount), repairList.Count, 2, 2);
                                },
                                ct).ConfigureAwait(false);

                            var repairedInfo = new FileInfo(item.FullPath);
                            string verifiedMd5 = !string.IsNullOrWhiteSpace(item.Entry.Md5)
                                ? item.Entry.Md5.Trim().ToLowerInvariant()
                                : await ComputeFileMd5HexAsync(item.FullPath, ct).ConfigureAwait(false);

                            _hashCache.SetVerifiedMd5(item.RelativeKey, repairedInfo.Length, repairedInfo.LastWriteTimeUtc.Ticks, verifiedMd5);
                            int updatedCount = Interlocked.Increment(ref repairedCount);
                            Interlocked.Increment(ref repairedFiles);
                            ReportProgress(progressDelegate, Math.Clamp(Volatile.Read(ref repairedBytes), 0L, repairTotalBytes), repairTotalBytes, updatedCount, repairList.Count, 2, 2);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
                        {
                            failures.Add((item, ex));
                        }
                    }

                    var firstFailures = new ConcurrentBag<(ValidatedResourceItem Item, Exception Error)>();
                    await Parallel.ForEachAsync(
                        repairList,
                        repairParallelOptions,
                        (item, ct) => new ValueTask(RepairOneAsync(item, firstFailures, ct))).ConfigureAwait(false);

                    if (!firstFailures.IsEmpty)
                    {
                        var retryTargets = new List<ValidatedResourceItem>(firstFailures.Count);
                        foreach ((ValidatedResourceItem failedItem, _) in firstFailures)
                        {
                            retryTargets.Add(failedItem);
                        }

                        var retryFailures = new ConcurrentBag<(ValidatedResourceItem Item, Exception Error)>();
                        await Parallel.ForEachAsync(
                            retryTargets,
                            repairParallelOptions,
                            (item, ct) => new ValueTask(RepairOneAsync(item, retryFailures, ct))).ConfigureAwait(false);

                        foreach ((_, Exception finalError) in retryFailures)
                        {
                            ExceptionDispatchInfo.Capture(finalError).Throw();
                        }
                    }
                }
                finally
                {
                    SpeedLimiterService.FreeServiceContext(throttleContext);
                }
            }
        }

        _hashCache.Save();
        if (repairCorrupted && File.Exists(Path.Combine(installDir, PgrGameManager.InstallingMarkerFileName)))
        {
            FinalizeInstalledVersionConfig(installDir);
        }

        ReportProgressState(progressStateDelegate, InstallProgressState.Completed);

        return new VerifyAndRepairResult
        {
            TotalFilesChecked = totalCount,
            CacheHits = cacheHits,
            DiskHashesComputed = diskHashesComputed,
            MissingOrCorruptedFiles = repairList.Count,
            RepairedFiles = repairedFiles,
            RemovedStaleFiles = removedStaleFiles
        };

        void AdvanceVerifyProgress(long itemSize)
        {
            long currentBytes = Interlocked.Add(ref verifiedBytes, itemSize);
            int currentCount = Interlocked.Increment(ref verifiedCount);
            ReportProgress(progressDelegate, currentBytes, totalBytes, currentCount, totalCount, 1, repairCorrupted ? 2 : 1);
        }
    }

    private async Task<bool> IsExistingFileValidAsync(
        string relativeKey,
        string fullPath,
        long expectedSize,
        string? expectedMd5,
        CancellationToken token)
    {
        if (!File.Exists(fullPath))
        {
            return false;
        }

        var fi = new FileInfo(fullPath);
        if (fi.Length != expectedSize)
        {
            return false;
        }

        long mtimeTicks = fi.LastWriteTimeUtc.Ticks;

        if (expectedSize == 0)
        {
            if (!string.IsNullOrWhiteSpace(expectedMd5) &&
                !string.Equals(expectedMd5.Trim(), EmptyFileMd5, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _hashCache.SetVerifiedMd5(relativeKey, 0, mtimeTicks, EmptyFileMd5);
            return true;
        }

        if (_hashCache.TryGetVerifiedMd5(relativeKey, expectedSize, mtimeTicks, out string cachedMd5) &&
            (string.IsNullOrWhiteSpace(expectedMd5) ||
             string.Equals(cachedMd5, expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string actualMd5 = await ComputeFileMd5HexAsync(fullPath, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(expectedMd5) ||
            string.Equals(actualMd5, expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _hashCache.SetVerifiedMd5(relativeKey, expectedSize, mtimeTicks, actualMd5);
            return true;
        }

        return false;
    }
}
