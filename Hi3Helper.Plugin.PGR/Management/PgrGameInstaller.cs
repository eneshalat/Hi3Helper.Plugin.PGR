using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR.Management;

[GeneratedComClass]
internal partial class PgrGameInstaller : GameInstallerBase, IDisposable
{
    private const string EmptyFileMd5 = "d41d8cd98f00b204e9800998ecf8427e";
    private const string PartialDownloadExtension = ".pgrdl";

    private static readonly string[] KnownGameLayoutFiles =
    [
        "PGR.exe",
        "version.json",
        "launcherDownloadConfig.json",
        PgrGameManager.InstallingMarkerFileName,
        "baselib.dll",
        "GameAssembly.dll",
        "PGRBase.dll",
        "UnityPlayer.dll"
    ];

    private static readonly string[] KnownGameLayoutDirectories =
    [
        "PGR_Data",
        "AntiCheatExpert",
        ".pgr_predownload",
        ".pgr_patch_tmp"
    ];

    private readonly PgrGameManager _gameManager;
    private readonly PgrFileHashCache _hashCache;
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _resourceCacheLock = new();
    private readonly Lock _progressCallbackLock = new();
    private readonly HttpClient? _downloadHttpClientOverride;
    private HttpClient? _ownedDownloadHttpClient;
    private CachedChannelResourceManifest? _cachedChannelResources;
    private int _disposed;

    internal bool IsInstanceDisposed => Volatile.Read(ref _disposed) != 0;

    internal PgrGameManager GameManagerInstance => _gameManager;

    private sealed record CachedChannelResourceManifest(
        bool Preload,
        string ResourcePath,
        long ManagerCacheGeneration,
        IReadOnlyList<string> CdnRoots,
        string BasePath,
        (string NormalizedKey, KuroResourceEntry Entry)[] Entries);

    public PgrGameInstaller(
        PgrGameManager gameManager,
        HttpClient? downloadHttpClientOverride = null,
        string? cacheDirOverride = null)
        : base(gameManager)
    {
        _gameManager = gameManager ?? throw new ArgumentNullException(nameof(gameManager));
        _hashCache = new PgrFileHashCache(gameManager.Region.ProfileName, cacheDirOverride);
        _downloadHttpClientOverride = downloadHttpClientOverride;

        if (_downloadHttpClientOverride is null)
        {
            _ownedDownloadHttpClient = PgrGameManager.CreateDefaultHttpClient();
        }
    }

    internal Task<int> InitializeAsync(CancellationToken token) => InitAsync(token);

    internal void Revive() => EnsureActive();

    internal Task<long> GetGameSizeInternalAsync(GameInstallerKind kind, CancellationToken token) =>
        GetGameSizeAsyncInner(kind, token);

    internal Task<long> GetGameDownloadedSizeInternalAsync(GameInstallerKind kind, CancellationToken token) =>
        GetGameDownloadedSizeAsyncInner(kind, token);

    internal Task StartInstallInternalAsync(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token) =>
        StartInstallAsyncInner(progressDelegate, progressStateDelegate, token);

    internal Task StartUpdateInternalAsync(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token) =>
        StartUpdateAsyncInner(progressDelegate, progressStateDelegate, token);

    internal Task StartPreloadInternalAsync(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token) =>
        StartPreloadAsyncInner(progressDelegate, progressStateDelegate, token);

    internal Task UninstallInternalAsync(CancellationToken token) => UninstallAsyncInner(token);

    protected override async Task<int> InitAsync(CancellationToken token)
    {
        EnsureActive();

        await _gameManager.InitializeAsync(token).ConfigureAwait(false);
        _hashCache.Load();
        return 0;
    }

    protected override async Task<long> GetGameSizeAsyncInner(GameInstallerKind gameInstallerKind, CancellationToken token)
    {
        EnsureActive();
        await InitAsync(token).ConfigureAwait(false);

        switch (gameInstallerKind)
        {
            case GameInstallerKind.Install:
            {
                ulong? configSize = _gameManager.CachedIndex?.Default?.Config?.Size;
                if (configSize is > 0)
                {
                    return (long)Math.Min(configSize.Value, (ulong)long.MaxValue);
                }

                (_, _, List<ValidatedResourceItem> items) = await LoadAndValidateChannelResourcesAsync(
                    installDir: null,
                    preload: false,
                    token).ConfigureAwait(false);
                return SumEntrySizes(items);
            }
            case GameInstallerKind.Update:
            {
                _gameManager.GetCurrentGameVersion(out GameVersion currentVersion);
                KuroGameConfigRef? patchConfig = _gameManager.FindPatchConfigForVersion(currentVersion, preload: false);
                if (patchConfig is not null && patchConfig.Size > 0)
                {
                    return (long)Math.Min(patchConfig.Size, (ulong)long.MaxValue);
                }

                (_, _, List<ValidatedResourceItem> items) = await LoadAndValidateChannelResourcesAsync(
                    installDir: null,
                    preload: false,
                    token).ConfigureAwait(false);
                return SumEntrySizes(items);
            }
            case GameInstallerKind.Preload:
            {
                return await GetPreloadSizeAsync(token).ConfigureAwait(false);
            }
            default:
                return 0L;
        }
    }

    protected override async Task<long> GetGameDownloadedSizeAsyncInner(GameInstallerKind gameInstallerKind, CancellationToken token)
    {
        EnsureActive();
        await InitAsync(token).ConfigureAwait(false);

        _gameManager.GetGamePath(out string? installDir);
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return 0L;
        }

        if (gameInstallerKind == GameInstallerKind.Preload)
        {
            return await GetPreloadDownloadedSizeAsync(installDir, token).ConfigureAwait(false);
        }

        if (gameInstallerKind is not (GameInstallerKind.Install or GameInstallerKind.Update))
        {
            return 0L;
        }

        if (gameInstallerKind == GameInstallerKind.Update)
        {
            _gameManager.GetCurrentGameVersion(out GameVersion currentVersion);
            KuroGameConfigRef? patchConfig = currentVersion != GameVersion.Empty
                ? _gameManager.FindPatchConfigForVersion(currentVersion, preload: false)
                : null;

            if (patchConfig is not null && patchConfig.Size > 0)
            {
                long patchExpectedSize = (long)Math.Min(patchConfig.Size, (ulong)long.MaxValue);
                if (!string.IsNullOrWhiteSpace(patchConfig.IndexFile))
                {
                    long? patchDownloaded = await TryGetPatchDownloadedSizeAsync(
                        installDir,
                        currentVersion,
                        patchConfig.IndexFile,
                        patchExpectedSize,
                        token).ConfigureAwait(false);
                    if (patchDownloaded.HasValue)
                    {
                        return Math.Min(patchDownloaded.Value, patchExpectedSize);
                    }
                }

                return 0L;
            }
        }

        (_, _, List<ValidatedResourceItem> items) = await LoadAndValidateChannelResourcesAsync(
            installDir,
            preload: false,
            token).ConfigureAwait(false);

        long total = 0;
        foreach (ValidatedResourceItem item in items)
        {
            token.ThrowIfCancellationRequested();

            long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);
            if (expectedSize <= 0)
            {
                continue;
            }

            if (File.Exists(item.FullPath))
            {
                var fi = new FileInfo(item.FullPath);
                if (fi.Length == expectedSize)
                {
                    total += expectedSize;
                    continue;
                }
            }

            string partialPath = item.FullPath + PartialDownloadExtension;
            if (File.Exists(partialPath))
            {
                var pfi = new FileInfo(partialPath);
                total += Math.Min(pfi.Length, expectedSize);
            }
        }

        return total;
    }

    protected override async Task StartInstallAsyncInner(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        EnsureActive();

        string installDir = EnsureAndGetGamePath();
        ReportProgressState(progressStateDelegate, InstallProgressState.Preparing);

        await InitAsync(token).ConfigureAwait(false);

        (IReadOnlyList<string> cdnRoots, string basePath, List<ValidatedResourceItem> items) =
            await LoadAndValidateChannelResourcesAsync(installDir, preload: false, token).ConfigureAwait(false);

        await SyncResourceItemsAsync(
            installDir,
            preloadDir: null,
            cdnRoots,
            basePath,
            items,
            removeStaleTrackedFiles: false,
            finalizeVersion: true,
            isUpdate: false,
            progressDelegate,
            progressStateDelegate,
            token).ConfigureAwait(false);
    }

    private async Task SyncResourceItemsAsync(
        string installDir,
        string? preloadDir,
        IReadOnlyList<string> cdnRoots,
        string basePath,
        List<ValidatedResourceItem> items,
        bool removeStaleTrackedFiles,
        bool finalizeVersion,
        bool isUpdate,
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        Directory.CreateDirectory(installDir);

        if (finalizeVersion && !isUpdate)
        {
            WriteInstallingMarker(installDir);
        }

        long totalBytes = SumEntrySizes(items);
        int totalCount = items.Count;
        long downloadedBytes = 0;
        int downloadedCount = 0;

        ReportProgressState(progressStateDelegate, InstallProgressState.Verify);

        var itemsToDownload = new ConcurrentBag<ValidatedResourceItem>();
        var manifestKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
            CancellationToken = token
        };

        bool anyVerifiedThisRun = false;
        try
        {
            await Parallel.ForEachAsync(items, parallelOptions, async (item, ct) =>
            {
                manifestKeys.TryAdd(item.RelativeKey, 0);

                long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);
                if (await IsExistingFileValidAsync(item.RelativeKey, item.FullPath, expectedSize, item.Entry.Md5, ct).ConfigureAwait(false))
                {
                    long updatedBytes = Interlocked.Add(ref downloadedBytes, expectedSize);
                    int updatedCount = Interlocked.Increment(ref downloadedCount);
                    ReportProgress(progressDelegate, updatedBytes, totalBytes, updatedCount, totalCount, 1, 2);
                    return;
                }

                string? preloadedPath = await TryGetValidPreloadedFileAsync(
                    preloadDir,
                    item.RelativeKey,
                    expectedSize,
                    item.Entry.Md5,
                    ct).ConfigureAwait(false);

                if (preloadedPath is not null)
                {
                    string tmpCopyPath = item.FullPath + ".pgrstage.tmp";
                    Directory.CreateDirectory(Path.GetDirectoryName(item.FullPath)!);
                    File.Copy(preloadedPath, tmpCopyPath, overwrite: true);
                    try
                    {
                        AtomicSwapBatchWithRollback([new SwapFileOperation(tmpCopyPath, item.FullPath)], OnBeforeSwapDestinationMove);
                    }
                    finally
                    {
                        DeleteFileIfExists(tmpCopyPath);
                    }

                    var preloadedInfo = new FileInfo(item.FullPath);
                    string preloadedMd5 = !string.IsNullOrWhiteSpace(item.Entry.Md5)
                        ? item.Entry.Md5.Trim().ToLowerInvariant()
                        : await ComputeFileMd5HexAsync(item.FullPath, ct).ConfigureAwait(false);
                    _hashCache.SetVerifiedMd5(item.RelativeKey, preloadedInfo.Length, preloadedInfo.LastWriteTimeUtc.Ticks, preloadedMd5);
                    anyVerifiedThisRun = true;

                    long updatedBytes = Interlocked.Add(ref downloadedBytes, expectedSize);
                    int updatedCount = Interlocked.Increment(ref downloadedCount);
                    ReportProgress(progressDelegate, updatedBytes, totalBytes, updatedCount, totalCount, 1, 2);
                    return;
                }

                long partialBytes = GetValidPartialDownloadLength(item.FullPath, expectedSize);
                if (partialBytes > 0)
                {
                    Interlocked.Add(ref downloadedBytes, partialBytes);
                }

                itemsToDownload.Add(item);
            }).ConfigureAwait(false);

            if (!itemsToDownload.IsEmpty)
            {
                ReportProgressState(progressStateDelegate, InstallProgressState.Download);

                nint throttleContext = SpeedLimiterService.CreateServiceContext();
                try
                {
                    async Task DownloadOneAsync(ValidatedResourceItem item, CancellationToken ct)
                    {
                        long expectedSize = (long)Math.Min(item.Entry.Size, (ulong)long.MaxValue);
                        string relativeUrl = ResolveEntryRelativeUrl(basePath, item.RelativeKey, item.Entry.FromFolder);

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
                                long updated = Interlocked.Add(ref downloadedBytes, delta);
                                long clamped = Math.Clamp(updated, 0L, totalBytes);
                                ReportProgress(progressDelegate, clamped, totalBytes, Volatile.Read(ref downloadedCount), totalCount, 2, 2);
                            },
                            ct).ConfigureAwait(false);

                        var fi = new FileInfo(item.FullPath);
                        string verifiedMd5 = !string.IsNullOrWhiteSpace(item.Entry.Md5)
                            ? item.Entry.Md5.Trim().ToLowerInvariant()
                            : await ComputeFileMd5HexAsync(item.FullPath, ct).ConfigureAwait(false);
                        _hashCache.SetVerifiedMd5(item.RelativeKey, fi.Length, fi.LastWriteTimeUtc.Ticks, verifiedMd5);
                        anyVerifiedThisRun = true;

                        int updatedCount = Interlocked.Increment(ref downloadedCount);
                        ReportProgress(progressDelegate, Math.Clamp(Volatile.Read(ref downloadedBytes), 0L, totalBytes), totalBytes, updatedCount, totalCount, 2, 2);
                    }

                    await RunWithSingleRetryPassAsync(
                        itemsToDownload,
                        parallelOptions,
                        DownloadOneAsync,
                        "resource download(s)").ConfigureAwait(false);
                }
                finally
                {
                    SpeedLimiterService.FreeServiceContext(throttleContext);
                }
            }

            if (removeStaleTrackedFiles)
            {
                foreach (string trackedKey in _hashCache.GetAllTrackedKeys())
                {
                    token.ThrowIfCancellationRequested();
                    if (manifestKeys.ContainsKey(trackedKey))
                    {
                        continue;
                    }

                    if (SafePathValidator.TryResolveSafePath(installDir, trackedKey, out string stalePath))
                    {
                        DeleteFileIfExists(stalePath);
                        DeleteFileIfExists(stalePath + PartialDownloadExtension);
                        PruneEmptyParentDirectories(stalePath, installDir);
                    }

                    _hashCache.Remove(trackedKey);
                    anyVerifiedThisRun = true;
                }
            }
        }
        finally
        {
            if (anyVerifiedThisRun)
            {
                _hashCache.Save();
            }
        }

        if (finalizeVersion)
        {
            FinalizeInstalledVersionConfig(installDir, isUpdate);
            ReportProgress(progressDelegate, totalBytes, totalBytes, totalCount, totalCount, 2, 2);
            ReportProgressState(progressStateDelegate, InstallProgressState.Completed);
        }
    }

    protected override async Task UninstallAsyncInner(CancellationToken token)
    {
        EnsureActive();
        token.ThrowIfCancellationRequested();

        _gameManager.GetGamePath(out string? rawInstallDir);
        if (string.IsNullOrWhiteSpace(rawInstallDir) || !Directory.Exists(rawInstallDir))
        {
            return;
        }

        string installDir = Path.GetFullPath(rawInstallDir);
        _hashCache.Load();

        var relativeTargetsToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string cachedKey in _hashCache.GetAllTrackedKeys())
        {
            relativeTargetsToDelete.Add(cachedKey);
        }

        // Best-effort manifest lookup only if index is already cached; never fail offline uninstall.
        if (_gameManager.CachedIndex?.Default?.Resources is not null && _gameManager.ActiveCdnRoots.Count > 0)
        {
            try
            {
                KuroResourceIndex resourceIndex = await _gameManager.ApiClient.FetchFromCdnJsonAsync(
                    _gameManager.ActiveCdnRoots,
                    _gameManager.CachedIndex.Default.Resources,
                    PgrJsonContext.Default.KuroResourceIndex,
                    token).ConfigureAwait(false);

                if (resourceIndex.Resource is not null)
                {
                    foreach (KuroResourceEntry? entry in resourceIndex.Resource)
                    {
                        if (entry is null || string.IsNullOrWhiteSpace(entry.Dest))
                        {
                            continue;
                        }

                        if (SafePathValidator.TryResolveSafePath(installDir, entry.Dest, out _))
                        {
                            relativeTargetsToDelete.Add(SafePathValidator.NormalizeRelativeKey(entry.Dest));
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                PgrLog.Warn(ex, "Best-effort manifest lookup during uninstall failed; proceeding with tracked and known layout cleanup.");
            }
        }

        foreach (string fileName in KnownGameLayoutFiles)
        {
            relativeTargetsToDelete.Add(fileName);
        }

        foreach (string relativeTarget in relativeTargetsToDelete)
        {
            token.ThrowIfCancellationRequested();

            if (!SafePathValidator.TryResolveSafePath(installDir, relativeTarget, out string fullPath))
            {
                continue;
            }

            DeleteFileIfExists(fullPath);
            DeleteFileIfExists(fullPath + PartialDownloadExtension);
            PruneEmptyParentDirectories(fullPath, installDir);
        }

        foreach (string dirName in KnownGameLayoutDirectories)
        {
            token.ThrowIfCancellationRequested();

            if (!SafePathValidator.TryResolveSafePath(installDir, dirName, out string fullDirPath))
            {
                continue;
            }

            if (Directory.Exists(fullDirPath))
            {
                Directory.Delete(fullDirPath, recursive: true);
            }
        }

        _hashCache.Clear();
        DeleteFileIfExists(_hashCache.CacheFilePath);
        _gameManager.LoadConfig();
    }

    public override void Dispose()
    {
        using (_lifecycleLock.EnterScope())
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            IsDisposed = true;
            if (_downloadHttpClientOverride is null)
            {
                _ownedDownloadHttpClient?.Dispose();
                _ownedDownloadHttpClient = null;
            }
        }

        InvalidateResourceCache();
        GC.SuppressFinalize(this);
    }

    internal void InvalidateResourceCache()
    {
        using (_resourceCacheLock.EnterScope())
        {
            _cachedChannelResources = null;
        }
    }

    private void EnsureActive()
    {
        using (_lifecycleLock.EnterScope())
        {
            Volatile.Write(ref _disposed, 0);
            IsDisposed = false;
        }
    }

    private HttpClient GetDownloadHttpClient()
    {
        using (_lifecycleLock.EnterScope())
        {
            Volatile.Write(ref _disposed, 0);
            IsDisposed = false;
            return _downloadHttpClientOverride ?? (_ownedDownloadHttpClient ??= PgrGameManager.CreateDefaultHttpClient());
        }
    }

    private async Task<(IReadOnlyList<string> CdnRoots, string BasePath, List<ValidatedResourceItem> Items)>
        LoadAndValidateChannelResourcesAsync(string? installDir, bool preload, CancellationToken token)
    {
        KuroIndexResponse? index = _gameManager.CachedIndex;
        KuroChannelConfig? channel = preload ? index?.Predownload : index?.Default;
        if (channel is null || string.IsNullOrWhiteSpace(channel.Resources))
        {
            throw new InvalidDataException("Kuro index response does not contain a valid resources manifest path.");
        }

        string resourcePath = channel.Resources.Trim();
        long managerCacheGeneration = _gameManager.CacheGeneration;

        CachedChannelResourceManifest? cached;
        using (_resourceCacheLock.EnterScope())
        {
            cached = _cachedChannelResources;
        }

        if (cached is null ||
            cached.Preload != preload ||
            cached.ManagerCacheGeneration != managerCacheGeneration ||
            !string.Equals(cached.ResourcePath, resourcePath, StringComparison.Ordinal))
        {
            IReadOnlyList<string> cdnRoots = KuroApiClient.OrderCdnRoots(channel.CdnList);
            if (cdnRoots.Count == 0)
            {
                cdnRoots = _gameManager.ActiveCdnRoots;
            }

            if (cdnRoots.Count == 0)
            {
                throw new InvalidDataException("Kuro index response does not contain any valid CDN roots.");
            }

            KuroResourceIndex resourceIndex = await _gameManager.ApiClient.FetchFromCdnJsonAsync(
                cdnRoots,
                resourcePath,
                PgrJsonContext.Default.KuroResourceIndex,
                token).ConfigureAwait(false);

            KuroResourceEntry[] rawEntries = resourceIndex.Resource ?? [];
            var normalizedEntries = new List<(string NormalizedKey, KuroResourceEntry Entry)>(rawEntries.Length);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (KuroResourceEntry? entry in rawEntries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Dest))
                {
                    throw new InvalidDataException("Manifest resource entry has an empty destination path.");
                }

                string normalizedKey = SafePathValidator.NormalizeRelativeKey(entry.Dest);
                if (!seenKeys.Add(normalizedKey))
                {
                    continue;
                }

                normalizedEntries.Add((normalizedKey, entry));
            }

            string basePath = !string.IsNullOrWhiteSpace(channel.ResourcesBasePath)
                ? channel.ResourcesBasePath.Trim()
                : (channel.Config?.BaseUrl?.Trim() ?? string.Empty);

            cached = new CachedChannelResourceManifest(
                preload,
                resourcePath,
                managerCacheGeneration,
                cdnRoots,
                basePath,
                normalizedEntries.ToArray());

            using (_resourceCacheLock.EnterScope())
            {
                if (_gameManager.CacheGeneration == managerCacheGeneration)
                {
                    _cachedChannelResources = cached;
                }
            }
        }

        var validated = new List<ValidatedResourceItem>(cached.Entries.Length);
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            string rootWithSep = SafePathValidator.PrepareRootPrefix(installDir, out string fullRoot);
            foreach ((string normalizedKey, KuroResourceEntry entry) in cached.Entries)
            {
                string fullPath = SafePathValidator.ResolveNormalizedKey(fullRoot, rootWithSep, normalizedKey);
                validated.Add(new ValidatedResourceItem(normalizedKey, fullPath, entry));
            }
        }
        else
        {
            foreach ((string normalizedKey, KuroResourceEntry entry) in cached.Entries)
            {
                validated.Add(new ValidatedResourceItem(normalizedKey, normalizedKey, entry));
            }
        }

        return (cached.CdnRoots, cached.BasePath, validated);
    }

    private void FinalizeInstalledVersionConfig(string installDir, bool isUpdate = false)
    {
        GameVersion targetVersion = GameVersion.Empty;

        if (isUpdate)
        {
            _gameManager.GetApiGameVersion(out targetVersion);

            string? diskVersion = UnityVersionReader.TryReadRootVersionJson(installDir)
                ?? UnityVersionReader.TryReadUnityGlobalGameManagersVersion(installDir);

            if (PgrVersionComparer.TryParseGameVersion(diskVersion, out GameVersion parsedDisk) &&
                (targetVersion == GameVersion.Empty || PgrVersionComparer.Compare(parsedDisk, targetVersion) >= 0))
            {
                targetVersion = parsedDisk;
            }
        }
        else
        {
            string? detected = UnityVersionReader.DetectInstalledVersion(installDir);
            if (PgrVersionComparer.TryParseGameVersion(detected, out GameVersion parsedDetected))
            {
                targetVersion = parsedDetected;
            }
            else
            {
                _gameManager.GetApiGameVersion(out targetVersion);
            }
        }

        if (targetVersion != GameVersion.Empty)
        {
            _gameManager.SetCurrentGameVersion(in targetVersion);
            _gameManager.SaveConfig();
        }

        // Delete the active install marker only after launcherDownloadConfig.json and version are saved.
        DeleteFileIfExists(Path.Combine(installDir, PgrGameManager.InstallingMarkerFileName));
    }

    private static void WriteInstallingMarker(string installDir)
    {
        string markerPath = Path.Combine(installDir, PgrGameManager.InstallingMarkerFileName);
        if (!File.Exists(markerPath))
        {
            File.WriteAllText(markerPath, "installing");
        }
    }

    private IReadOnlyList<string> ResolveChannelCdnRoots(KuroChannelConfig channel)
    {
        IReadOnlyList<string> cdnRoots = KuroApiClient.OrderCdnRoots(channel.CdnList);
        if (cdnRoots.Count == 0)
        {
            cdnRoots = _gameManager.ActiveCdnRoots;
        }

        if (cdnRoots.Count == 0)
        {
            throw new InvalidDataException("Kuro index response does not contain any valid CDN roots.");
        }

        return cdnRoots;
    }

    private static string? ResolveChannelVersionDirectory(KuroChannelConfig channel, string? canonicalVersion)
    {
        string? raw = !string.IsNullOrWhiteSpace(canonicalVersion)
            ? canonicalVersion.Trim()
            : (!string.IsNullOrWhiteSpace(channel.Version) ? channel.Version.Trim() : channel.Config?.Version?.Trim());

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string normalized = SafePathValidator.NormalizeRelativeKey(raw);
        if (normalized.Contains('/'))
        {
            throw new InvalidDataException($"Invalid version directory name: '{raw}'.");
        }

        return normalized;
    }

    private static string ResolveEntryRelativeUrl(string resourcesBasePath, string normalizedDest, string? fromFolder)
    {
        string baseFolder = !string.IsNullOrWhiteSpace(fromFolder) ? fromFolder.Trim() : resourcesBasePath;
        if (string.IsNullOrWhiteSpace(baseFolder))
        {
            return normalizedDest;
        }

        return baseFolder.TrimEnd('/', '\\').Replace('\\', '/') + "/" + normalizedDest;
    }

    private static long SumEntrySizes(IReadOnlyList<ValidatedResourceItem> items)
    {
        ulong sum = 0;
        foreach (ValidatedResourceItem item in items)
        {
            sum += item.Entry.Size;
        }

        return (long)Math.Min(sum, (ulong)long.MaxValue);
    }

    private void ReportProgressState(InstallProgressStateDelegate? progressStateDelegate, InstallProgressState state)
    {
        if (progressStateDelegate is null)
        {
            return;
        }

        using (_progressCallbackLock.EnterScope())
        {
            progressStateDelegate(state);
        }
    }

    private void ReportProgress(
        InstallProgressDelegate? progressDelegate,
        long downloadedBytes,
        long totalBytes,
        int downloadedCount,
        int totalCount,
        int stateCount,
        int totalStates)
    {
        if (progressDelegate is null)
        {
            return;
        }

        var progress = new InstallProgress
        {
            DownloadedBytes = downloadedBytes,
            TotalBytesToDownload = totalBytes,
            DownloadedCount = downloadedCount,
            TotalCountToDownload = totalCount,
            StateCount = stateCount,
            TotalStateToComplete = totalStates
        };

        using (_progressCallbackLock.EnterScope())
        {
            progressDelegate(in progress);
        }
    }

    private static async Task RunWithSingleRetryPassAsync<TItem>(
        IEnumerable<TItem> items,
        ParallelOptions parallelOptions,
        Func<TItem, CancellationToken, Task> workAsync,
        string retryItemDescription)
    {
        CancellationToken outerToken = parallelOptions.CancellationToken;

        async Task ExecuteOneAsync(
            TItem item,
            ConcurrentBag<(TItem Item, Exception Error)> failures,
            CancellationToken ct)
        {
            try
            {
                await workAsync(item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (outerToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
            {
                failures.Add((item, ex));
            }
        }

        var firstPassFailures = new ConcurrentBag<(TItem Item, Exception Error)>();
        await Parallel.ForEachAsync(
            items,
            parallelOptions,
            (item, ct) => new ValueTask(ExecuteOneAsync(item, firstPassFailures, ct))).ConfigureAwait(false);

        if (firstPassFailures.IsEmpty)
        {
            return;
        }

        var retryItems = new List<TItem>(firstPassFailures.Count);
        foreach ((TItem failedItem, _) in firstPassFailures)
        {
            retryItems.Add(failedItem);
        }

        PgrLog.Warn("Retrying {0} failed {1} after initial parallel pass.", retryItems.Count, retryItemDescription);
        var retryFailures = new ConcurrentBag<(TItem Item, Exception Error)>();

        await Parallel.ForEachAsync(
            retryItems,
            parallelOptions,
            (item, ct) => new ValueTask(ExecuteOneAsync(item, retryFailures, ct))).ConfigureAwait(false);

        foreach ((_, Exception finalError) in retryFailures)
        {
            ExceptionDispatchInfo.Capture(finalError).Throw();
        }
    }

    private async Task<long?> TryGetPatchDownloadedSizeAsync(
        string installDir,
        GameVersion currentVersion,
        string patchIndexRelativePath,
        long patchExpectedTotalSize,
        CancellationToken token)
    {
        KuroChannelConfig? channel = _gameManager.CachedIndex?.Default;
        if (channel is null)
        {
            return null;
        }

        IReadOnlyList<string> cdnRoots = ResolveChannelCdnRoots(channel);
        KuroPatchIndex patchIndex;
        try
        {
            patchIndex = await _gameManager.ApiClient.FetchFromCdnJsonAsync(
                cdnRoots,
                patchIndexRelativePath,
                PgrJsonContext.Default.KuroPatchIndex,
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
        {
            return null;
        }

        if (patchIndex.Resource is null || patchIndex.Resource.Length == 0)
        {
            return 0L;
        }

        string? targetVersionDir = ResolveChannelVersionDirectory(channel, _gameManager.CanonicalTargetVersionString);
        string? preloadDir = targetVersionDir is not null &&
                             SafePathValidator.TryResolveSafePath(Path.Combine(installDir, PreloadDirectoryName), targetVersionDir, out string resolvedPreload)
            ? resolvedPreload
            : null;
        string patchTempDir = Path.Combine(installDir, PatchTempDirectoryName);
        string patchDownloadDir = Path.Combine(patchTempDir, "downloads");
        string expectedPatchTag = BuildPatchStateTag(currentVersion, targetVersionDir, patchIndexRelativePath);
        bool usePatchTemp = !TryReadPatchStateTag(patchTempDir, out string? existingTag) ||
                            string.Equals(existingTag, expectedPatchTag, StringComparison.Ordinal);

        var groupDiffKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (patchIndex.GroupInfos is not null)
        {
            foreach (KuroPatchGroupInfo? group in patchIndex.GroupInfos)
            {
                if (group is not null && !string.IsNullOrWhiteSpace(group.Dest) &&
                    SafePathValidator.TryResolveSafePath(patchDownloadDir, group.Dest, out _))
                {
                    groupDiffKeys.Add(SafePathValidator.NormalizeRelativeKey(group.Dest));
                }
            }
        }

        long total = 0;
        int directIndex = 0;

        foreach (KuroResourceEntry? entry in patchIndex.Resource)
        {
            token.ThrowIfCancellationRequested();

            if (entry is null || string.IsNullOrWhiteSpace(entry.Dest))
            {
                continue;
            }

            long expectedSize = (long)Math.Min(entry.Size, (ulong)long.MaxValue);
            if (expectedSize <= 0)
            {
                continue;
            }

            if (!SafePathValidator.TryResolveSafePath(installDir, entry.Dest, out string installDestPath))
            {
                continue;
            }

            string normalizedKey = SafePathValidator.NormalizeRelativeKey(entry.Dest);
            bool isArchiveOrDiff = IsKrZipPath(normalizedKey) ||
                                   groupDiffKeys.Contains(normalizedKey) ||
                                   IsDiffArchivePath(normalizedKey);

            long matchedBytes = 0;

            if (!string.IsNullOrWhiteSpace(preloadDir) &&
                SafePathValidator.TryResolveSafePath(preloadDir, normalizedKey, out string preloadedPath))
            {
                matchedBytes = Math.Max(matchedBytes, GetDownloadedOrPartialFileBytes(preloadedPath, expectedSize));
            }

            if (isArchiveOrDiff)
            {
                if (usePatchTemp &&
                    SafePathValidator.TryResolveSafePath(patchDownloadDir, normalizedKey, out string dlPath))
                {
                    matchedBytes = Math.Max(matchedBytes, GetDownloadedOrPartialFileBytes(dlPath, expectedSize));
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(entry.Md5) &&
                    await IsExistingFileValidAsync(normalizedKey, installDestPath, expectedSize, entry.Md5, token).ConfigureAwait(false))
                {
                    matchedBytes = expectedSize;
                }
                else if (usePatchTemp)
                {
                    string directTmpRoot = Path.Combine(patchTempDir, $"direct_{directIndex}");
                    if (SafePathValidator.TryResolveSafePath(directTmpRoot, normalizedKey, out string stagedDirectPath))
                    {
                        matchedBytes = Math.Max(matchedBytes, GetDownloadedOrPartialFileBytes(stagedDirectPath, expectedSize));
                    }
                }

                directIndex++;
            }

            total += matchedBytes;
        }

        return Math.Min(total, patchExpectedTotalSize);
    }

    private static long GetDownloadedOrPartialFileBytes(string filePath, long expectedSize)
    {
        if (expectedSize <= 0)
        {
            return 0L;
        }

        if (File.Exists(filePath))
        {
            long length = new FileInfo(filePath).Length;
            if (length == expectedSize)
            {
                return expectedSize;
            }
        }

        return GetValidPartialDownloadLength(filePath, expectedSize);
    }

    private static long GetValidPartialDownloadLength(string destinationPath, long expectedSize)
    {
        if (expectedSize <= 0)
        {
            return 0L;
        }

        string partialPath = destinationPath + PartialDownloadExtension;
        if (!File.Exists(partialPath))
        {
            return 0L;
        }

        long partialLength = new FileInfo(partialPath).Length;
        return partialLength > 0 && partialLength <= expectedSize ? partialLength : 0L;
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void PruneEmptyParentDirectories(string filePath, string rootDirectory)
    {
        string fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? current = Path.GetDirectoryName(filePath);

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        while (!string.IsNullOrEmpty(current))
        {
            string normalizedCurrent = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedCurrent, fullRoot, comparison))
            {
                break;
            }

            if (!Directory.Exists(normalizedCurrent))
            {
                current = Path.GetDirectoryName(normalizedCurrent);
                continue;
            }

            using IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(normalizedCurrent).GetEnumerator();
            if (entries.MoveNext())
            {
                break;
            }

            Directory.Delete(normalizedCurrent, recursive: false);
            current = Path.GetDirectoryName(normalizedCurrent);
        }
    }

    private readonly record struct ValidatedResourceItem(
        string RelativeKey,
        string FullPath,
        KuroResourceEntry Entry);
}
