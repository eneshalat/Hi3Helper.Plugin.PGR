using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR.Management;

internal partial class PgrGameInstaller
{
    private const string StagingManifestFileName = "staging-manifest.json";

    protected override async Task StartPreloadAsyncInner(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        EnsureActive();

        string installDir = EnsureAndGetGamePath();
        ReportProgressState(progressStateDelegate, InstallProgressState.Preparing);

        await InitAsync(token).ConfigureAwait(false);

        KuroChannelConfig? preloadChannel = _gameManager.CachedIndex?.Predownload;
        if (preloadChannel is null)
        {
            ReportProgressState(progressStateDelegate, InstallProgressState.Completed);
            return;
        }

        PreloadStagePlan plan = await BuildPreloadStagePlanAsync(installDir, preloadChannel, token).ConfigureAwait(false);
        Directory.CreateDirectory(plan.StagingDir);

        long totalBytes = SumPreloadSizes(plan.Items);
        int totalCount = plan.Items.Count;
        long downloadedBytes = 0;
        int downloadedCount = 0;

        ReportProgressState(progressStateDelegate, InstallProgressState.Verify);

        var itemsToDownload = new ConcurrentBag<PreloadStageItem>();
        var stagedEntriesBag = new ConcurrentBag<string>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
            CancellationToken = token
        };

        await Parallel.ForEachAsync(plan.Items, parallelOptions, async (item, ct) =>
        {
            stagedEntriesBag.Add(item.RelativeKey);

            string? validStaged = await TryGetValidPreloadedFileAsync(
                plan.StagingDir,
                item.RelativeKey,
                item.ExpectedSize,
                item.ExpectedMd5,
                ct).ConfigureAwait(false);

            if (validStaged is not null)
            {
                long updatedBytes = Interlocked.Add(ref downloadedBytes, item.ExpectedSize);
                int updatedCount = Interlocked.Increment(ref downloadedCount);
                ReportProgress(progressDelegate, updatedBytes, totalBytes, updatedCount, totalCount, 1, 2);
                return;
            }

            long partialBytes = GetValidPartialDownloadLength(item.StagedFullPath, item.ExpectedSize);
            if (partialBytes > 0)
            {
                Interlocked.Add(ref downloadedBytes, partialBytes);
            }

            itemsToDownload.Add(item);
        }).ConfigureAwait(false);

        List<string> stagedEntries = [.. stagedEntriesBag];

        if (!itemsToDownload.IsEmpty)
        {
            ReportProgressState(progressStateDelegate, InstallProgressState.Download);

            nint throttleContext = SpeedLimiterService.CreateServiceContext();
            try
            {
                async Task DownloadPreloadOneAsync(
                    PreloadStageItem item,
                    ConcurrentBag<(PreloadStageItem Item, Exception Error)> failures,
                    CancellationToken ct)
                {
                    try
                    {
                        if (item.HasKnownSize)
                        {
                            await DownloadFileWithResumeAsync(
                                plan.CdnRoots,
                                item.RelativeUrl,
                                item.StagedFullPath,
                                item.ExpectedSize,
                                item.ExpectedMd5,
                                item.ChunkInfos,
                                throttleContext,
                                delta =>
                                {
                                    long updated = Math.Clamp(Interlocked.Add(ref downloadedBytes, delta), 0L, Math.Max(totalBytes, 1L));
                                    ReportProgress(progressDelegate, updated, totalBytes, Volatile.Read(ref downloadedCount), totalCount, 2, 2);
                                },
                                ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await DownloadUnlistedFileAsync(
                                plan.CdnRoots,
                                item.RelativeUrl,
                                item.StagedFullPath,
                                throttleContext,
                                delta =>
                                {
                                    long updated = Math.Clamp(Interlocked.Add(ref downloadedBytes, delta), 0L, Math.Max(totalBytes, 1L));
                                    ReportProgress(progressDelegate, updated, totalBytes, Volatile.Read(ref downloadedCount), totalCount, 2, 2);
                                },
                                ct).ConfigureAwait(false);
                        }

                        int updatedCount = Interlocked.Increment(ref downloadedCount);
                        ReportProgress(
                            progressDelegate,
                            Math.Clamp(Volatile.Read(ref downloadedBytes), 0L, Math.Max(totalBytes, 1L)),
                            totalBytes,
                            updatedCount,
                            totalCount,
                            2,
                            2);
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

                var firstFailures = new ConcurrentBag<(PreloadStageItem Item, Exception Error)>();
                await Parallel.ForEachAsync(
                    itemsToDownload,
                    parallelOptions,
                    (item, ct) => new ValueTask(DownloadPreloadOneAsync(item, firstFailures, ct))).ConfigureAwait(false);

                if (!firstFailures.IsEmpty)
                {
                    var retryTargets = new List<PreloadStageItem>(firstFailures.Count);
                    foreach ((PreloadStageItem failedItem, _) in firstFailures)
                    {
                        retryTargets.Add(failedItem);
                    }

                    var retryFailures = new ConcurrentBag<(PreloadStageItem Item, Exception Error)>();
                    await Parallel.ForEachAsync(
                        retryTargets,
                        parallelOptions,
                        (item, ct) => new ValueTask(DownloadPreloadOneAsync(item, retryFailures, ct))).ConfigureAwait(false);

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

        WritePreloadStagingManifestAtomically(
            plan.StagingDir,
            new PgrPreloadStagingManifest
            {
                TargetVersion = plan.TargetVersion,
                SourceVersion = plan.SourceVersion,
                PatchIndexUrl = plan.PatchIndexUrl,
                Entries = stagedEntries
            });

        ReportProgress(progressDelegate, totalBytes, totalBytes, totalCount, totalCount, 2, 2);
        ReportProgressState(progressStateDelegate, InstallProgressState.Completed);
    }

    private async Task<long> GetPreloadSizeAsync(CancellationToken token)
    {
        KuroChannelConfig? preloadChannel = _gameManager.CachedIndex?.Predownload;
        if (preloadChannel is null)
        {
            return 0L;
        }

        _gameManager.GetGamePath(out string? installDir);
        PreloadStagePlan plan = await BuildPreloadStagePlanAsync(installDir, preloadChannel, token).ConfigureAwait(false);
        long computed = SumPreloadSizes(plan.Items);
        if (computed > 0)
        {
            return computed;
        }

        return preloadChannel.Config is not null
            ? (long)Math.Min(preloadChannel.Config.Size, (ulong)long.MaxValue)
            : 0L;
    }

    private async Task<long> GetPreloadDownloadedSizeAsync(string installDir, CancellationToken token)
    {
        KuroChannelConfig? preloadChannel = _gameManager.CachedIndex?.Predownload;
        if (preloadChannel is null)
        {
            return 0L;
        }

        PreloadStagePlan plan = await BuildPreloadStagePlanAsync(installDir, preloadChannel, token).ConfigureAwait(false);
        if (!Directory.Exists(plan.StagingDir))
        {
            return 0L;
        }

        long total = 0;
        foreach (PreloadStageItem item in plan.Items)
        {
            token.ThrowIfCancellationRequested();

            if (item.ExpectedSize <= 0)
            {
                continue;
            }

            if (File.Exists(item.StagedFullPath))
            {
                var fi = new FileInfo(item.StagedFullPath);
                if (fi.Length == item.ExpectedSize)
                {
                    total += item.ExpectedSize;
                    continue;
                }
            }

            total += GetValidPartialDownloadLength(item.StagedFullPath, item.ExpectedSize);
        }

        return total;
    }

    private async Task<PreloadStagePlan> BuildPreloadStagePlanAsync(
        string? installDir,
        KuroChannelConfig preloadChannel,
        CancellationToken token)
    {
        IReadOnlyList<string> cdnRoots = ResolveChannelCdnRoots(preloadChannel);
        string targetVersion = ResolveChannelVersionDirectory(preloadChannel, _gameManager.CanonicalPreloadVersionString)
            ?? throw new InvalidDataException("Kuro predownload channel does not specify a valid target version.");

        string stagingDir = !string.IsNullOrWhiteSpace(installDir)
            ? SafePathValidator.ResolveSafePath(Path.Combine(installDir, PreloadDirectoryName), targetVersion)
            : targetVersion;

        _gameManager.LoadConfig();
        _gameManager.GetCurrentGameVersion(out GameVersion currentVersion);
        string sourceVersion = currentVersion != GameVersion.Empty
            ? PgrVersionComparer.ToNormalizedString(currentVersion)
            : string.Empty;

        KuroGameConfigRef? patchConfig = currentVersion != GameVersion.Empty
            ? _gameManager.FindPatchConfigForVersion(currentVersion, preload: true)
            : null;

        var items = new List<PreloadStageItem>();

        if (patchConfig is not null && !string.IsNullOrWhiteSpace(patchConfig.IndexFile))
        {
            KuroPatchIndex patchIndex = await _gameManager.ApiClient.FetchFromCdnJsonAsync(
                cdnRoots,
                patchConfig.IndexFile,
                PgrJsonContext.Default.KuroPatchIndex,
                token).ConfigureAwait(false);

            string patchBaseUrl = patchConfig.BaseUrl?.Trim() ?? string.Empty;
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (patchIndex.Resource is not null)
            {
                foreach (KuroResourceEntry? entry in patchIndex.Resource)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Dest))
                    {
                        throw new InvalidDataException("Preload patch resource entry has an empty destination path.");
                    }

                    string key = SafePathValidator.NormalizeRelativeKey(entry.Dest);
                    string stagedPath = !string.IsNullOrWhiteSpace(installDir)
                        ? SafePathValidator.ResolveSafePath(stagingDir, entry.Dest)
                        : key;

                    if (!seenKeys.Add(key))
                    {
                        continue;
                    }

                    string relativeUrl = ResolveEntryRelativeUrl(patchBaseUrl, key, entry.FromFolder);
                    long expectedSize = (long)Math.Min(entry.Size, (ulong)long.MaxValue);
                    items.Add(new PreloadStageItem(key, relativeUrl, stagedPath, expectedSize, entry.Md5, entry.ChunkInfos, HasKnownSize: true));
                }
            }

            if (patchIndex.GroupInfos is not null)
            {
                foreach (KuroPatchGroupInfo? group in patchIndex.GroupInfos)
                {
                    if (group is null || string.IsNullOrWhiteSpace(group.Dest))
                    {
                        throw new InvalidDataException("Preload patch groupInfos entry has an empty destination path.");
                    }

                    string key = SafePathValidator.NormalizeRelativeKey(group.Dest);
                    string stagedPath = !string.IsNullOrWhiteSpace(installDir)
                        ? SafePathValidator.ResolveSafePath(stagingDir, group.Dest)
                        : key;

                    if (!seenKeys.Add(key))
                    {
                        continue;
                    }

                    string relativeUrl = ResolveEntryRelativeUrl(patchBaseUrl, key, null);
                    items.Add(new PreloadStageItem(key, relativeUrl, stagedPath, 0L, null, null, HasKnownSize: false));
                }
            }

            return new PreloadStagePlan(targetVersion, sourceVersion, stagingDir, patchConfig.IndexFile, cdnRoots, items);
        }

        // No matching patchConfig: stage changed full files from predownload resource.json
        (IReadOnlyList<string> resourceCdns, string basePath, List<ValidatedResourceItem> resourceItems) =
            await LoadAndValidateChannelResourcesAsync(installDir, preload: true, token).ConfigureAwait(false);

        var parallelStageBag = new ConcurrentBag<PreloadStageItem>();
        await Parallel.ForEachAsync(
            resourceItems,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount), CancellationToken = token },
            async (item, ct) =>
            {
                long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);
                if (!string.IsNullOrWhiteSpace(installDir) &&
                    await IsExistingFileValidAsync(item.RelativeKey, item.FullPath, expectedSize, item.Entry.Md5, ct).ConfigureAwait(false))
                {
                    return;
                }

                string stagedPath = !string.IsNullOrWhiteSpace(installDir)
                    ? SafePathValidator.ResolveSafePath(stagingDir, item.RelativeKey)
                    : item.RelativeKey;
                string relativeUrl = ResolveEntryRelativeUrl(basePath, item.RelativeKey, item.Entry.FromFolder);
                parallelStageBag.Add(new PreloadStageItem(item.RelativeKey, relativeUrl, stagedPath, expectedSize, item.Entry.Md5, item.Entry.ChunkInfos, HasKnownSize: true));
            }).ConfigureAwait(false);

        items.AddRange(parallelStageBag);

        return new PreloadStagePlan(targetVersion, sourceVersion, stagingDir, null, resourceCdns, items);
    }

    private static void WritePreloadStagingManifestAtomically(string stagingDir, PgrPreloadStagingManifest manifest)
    {
        Directory.CreateDirectory(stagingDir);
        string manifestPath = Path.Combine(stagingDir, StagingManifestFileName);
        string tempPath = Path.Combine(stagingDir, $"{StagingManifestFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                PgrJsonContext.Default.PgrPreloadStagingManifest);

            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, manifestPath, overwrite: true);
        }
        finally
        {
            DeleteFileIfExists(tempPath);
        }
    }

    private static long SumPreloadSizes(IReadOnlyList<PreloadStageItem> items)
    {
        ulong sum = 0;
        foreach (PreloadStageItem item in items)
        {
            if (item.ExpectedSize > 0)
            {
                sum += (ulong)item.ExpectedSize;
            }
        }

        return (long)Math.Min(sum, (ulong)long.MaxValue);
    }

    private sealed record PreloadStageItem(
        string RelativeKey,
        string RelativeUrl,
        string StagedFullPath,
        long ExpectedSize,
        string? ExpectedMd5,
        KuroChunkInfo[]? ChunkInfos,
        bool HasKnownSize);

    private sealed record PreloadStagePlan(
        string TargetVersion,
        string SourceVersion,
        string StagingDir,
        string? PatchIndexUrl,
        IReadOnlyList<string> CdnRoots,
        List<PreloadStageItem> Items);
}
