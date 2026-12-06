using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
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
    private const string PatchTempDirectoryName = ".pgr_patch_tmp";
    private const string PatchStateMarkerFileName = ".patch-state.txt";
    private const string PreloadDirectoryName = ".pgr_predownload";
    private const string PatchBackupExtension = ".pgrbak";

    private sealed class PatchSecurityViolationException(string message, Exception? innerException = null)
        : Exception(message, innerException);

    internal readonly record struct SwapFileOperation(string StagedPath, string DestinationPath);

    internal Action<string, string>? OnBeforeSwapDestinationMove { get; set; }

    protected override async Task StartUpdateAsyncInner(
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        EnsureActive();

        string installDir = EnsureAndGetGamePath();
        ReportProgressState(progressStateDelegate, InstallProgressState.Preparing);

        await InitAsync(token).ConfigureAwait(false);
        _gameManager.LoadConfig();
        _gameManager.GetCurrentGameVersion(out GameVersion currentVersion);

        KuroChannelConfig? channel = _gameManager.CachedIndex?.Default;
        if (channel is null)
        {
            throw new InvalidDataException("Kuro index response does not contain a default channel.");
        }

        IReadOnlyList<string> cdnRoots = ResolveChannelCdnRoots(channel);
        string? targetVersionDir = ResolveChannelVersionDirectory(channel, _gameManager.CanonicalTargetVersionString);
        string? preloadDir = targetVersionDir is not null
            ? SafePathValidator.ResolveSafePath(Path.Combine(installDir, PreloadDirectoryName), targetVersionDir)
            : null;

        KuroGameConfigRef? patchConfig = currentVersion != GameVersion.Empty
            ? _gameManager.FindPatchConfigForVersion(currentVersion, preload: false)
            : null;

        if (patchConfig is null || string.IsNullOrWhiteSpace(patchConfig.IndexFile))
        {
            await SyncFullResourcesForUpdateAsync(
                installDir,
                preloadDir,
                removeStaleTrackedFiles: true,
                progressDelegate,
                progressStateDelegate,
                token).ConfigureAwait(false);

            CleanupDirectoryIfExists(Path.Combine(installDir, PatchTempDirectoryName));
            CleanupDirectoryIfExists(preloadDir);
            return;
        }

        KuroPatchIndex? patchIndex = null;
        try
        {
            patchIndex = await _gameManager.ApiClient.FetchFromCdnJsonAsync(
                cdnRoots,
                patchConfig.IndexFile,
                PgrJsonContext.Default.KuroPatchIndex,
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
        {
            PgrLog.Warn(ex, "Failed to fetch or parse patch index '{0}'; falling back to full resource sync.", patchConfig.IndexFile);
        }

        if (patchIndex is null)
        {
            await SyncFullResourcesForUpdateAsync(
                installDir,
                preloadDir,
                removeStaleTrackedFiles: true,
                progressDelegate,
                progressStateDelegate,
                token).ConfigureAwait(false);

            CleanupDirectoryIfExists(Path.Combine(installDir, PatchTempDirectoryName));
            CleanupDirectoryIfExists(preloadDir);
            return;
        }

        string patchTempDir = Path.Combine(installDir, PatchTempDirectoryName);
        string patchDownloadDir = Path.Combine(patchTempDir, "downloads");

        // Pre-validate every manifest path before performing any disk I/O.
        ValidatedPatchPlan plan = ValidatePatchIndexPaths(installDir, patchDownloadDir, patchIndex);

        Directory.CreateDirectory(installDir);
        string expectedPatchTag = BuildPatchStateTag(currentVersion, targetVersionDir, patchConfig.IndexFile);
        PreparePatchTempDirectory(patchTempDir, patchDownloadDir, expectedPatchTag);

        try
        {
            await ExecutePatchPlanAsync(
                installDir,
                patchTempDir,
                patchDownloadDir,
                preloadDir,
                cdnRoots,
                patchConfig.BaseUrl?.Trim() ?? string.Empty,
                plan,
                progressDelegate,
                progressStateDelegate,
                token).ConfigureAwait(false);
        }
        catch (PatchSecurityViolationException ex)
        {
            CleanupDirectoryIfExists(patchTempDir);
            throw new InvalidDataException(ex.Message, ex);
        }

        CleanupDirectoryIfExists(patchTempDir);
        CleanupDirectoryIfExists(preloadDir);
    }

    internal static void AtomicSwapBatchWithRollback(
        IReadOnlyList<SwapFileOperation> operations,
        Action<string, string>? onBeforeDestinationMove = null)
    {
        ArgumentNullException.ThrowIfNull(operations);

        if (operations.Count == 0)
        {
            return;
        }

        var completedBackups = new List<(string DestinationPath, string BackupPath, bool DestinationWasReplaced)>(operations.Count);

        try
        {
            foreach (SwapFileOperation op in operations)
            {
                string? destDir = Path.GetDirectoryName(op.DestinationPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                string backupPath = op.DestinationPath + PatchBackupExtension;
                bool hadOriginal = File.Exists(op.DestinationPath);

                if (hadOriginal)
                {
                    DeleteFileIfExists(backupPath);
                    File.Move(op.DestinationPath, backupPath);
                    completedBackups.Add((op.DestinationPath, backupPath, false));
                }
                else
                {
                    completedBackups.Add((op.DestinationPath, string.Empty, false));
                }

                onBeforeDestinationMove?.Invoke(op.StagedPath, op.DestinationPath);
                File.Move(op.StagedPath, op.DestinationPath, overwrite: true);

                int idx = completedBackups.Count - 1;
                completedBackups[idx] = (op.DestinationPath, hadOriginal ? backupPath : string.Empty, true);
            }
        }
        catch
        {
            for (int i = completedBackups.Count - 1; i >= 0; i--)
            {
                (string destPath, string backupPath, bool destinationWasReplaced) = completedBackups[i];
                try
                {
                    if (destinationWasReplaced)
                    {
                        DeleteFileIfExists(destPath);
                    }

                    if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                    {
                        File.Move(backupPath, destPath, overwrite: true);
                    }
                }
                catch (Exception rollbackEx)
                {
                    PgrLog.Warn(rollbackEx, "Rollback failed while restoring '{0}'.", destPath);
                }
            }

            throw;
        }

        // Best-effort cleanup after commit so a locked .pgrbak never triggers rollback of committed destination files.
        foreach ((_, string backupPath, _) in completedBackups)
        {
            if (string.IsNullOrEmpty(backupPath))
            {
                continue;
            }

            try
            {
                DeleteFileIfExists(backupPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PgrLog.Warn(ex, "Failed to delete patch backup file '{0}' after commit.", backupPath);
            }
        }
    }

    private async Task ExecutePatchPlanAsync(
        string installDir,
        string patchTempDir,
        string patchDownloadDir,
        string? preloadDir,
        IReadOnlyList<string> cdnRoots,
        string patchBaseUrl,
        ValidatedPatchPlan plan,
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        var groupDiffKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ValidatedPatchGroup group in plan.Groups)
        {
            groupDiffKeys.Add(group.DiffRelativeKey);
        }

        var resourceByKey = new Dictionary<string, ValidatedPatchResource>(StringComparer.OrdinalIgnoreCase);
        var archiveResources = new List<ValidatedPatchResource>();
        var directResources = new List<ValidatedPatchResource>();

        foreach (ValidatedPatchResource res in plan.Resources)
        {
            resourceByKey[res.RelativeKey] = res;

            if (IsKrZipPath(res.RelativeKey))
            {
                archiveResources.Add(res);
            }
            else if (groupDiffKeys.Contains(res.RelativeKey) || IsDiffArchivePath(res.RelativeKey))
            {
                // Diff archives are fetched and executed by groupInfos processing.
            }
            else
            {
                directResources.Add(res);
            }
        }

        long totalBytes = ComputePatchWorkTotalBytes(plan);
        int totalCount = plan.Groups.Count + archiveResources.Count + directResources.Count;
        long completedBytes = 0;
        int completedCount = 0;

        var failedTargetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool fullFallbackRequired = false;

        nint throttleContext = SpeedLimiterService.CreateServiceContext();
        try
        {
            ReportProgressState(progressStateDelegate, InstallProgressState.Download);

            // 1. Apply groupInfos (KrDiff / HDiff13 / Kuro HDiff19)
            for (int groupIndex = 0; groupIndex < plan.Groups.Count; groupIndex++)
            {
                token.ThrowIfCancellationRequested();
                ValidatedPatchGroup group = plan.Groups[groupIndex];

                resourceByKey.TryGetValue(group.DiffRelativeKey, out ValidatedPatchResource? diffResource);

                bool groupSucceeded = false;
                bool isGroupSecurityFailure = false;
                try
                {
                    groupSucceeded = await TryApplyGroupPatchAsync(
                        installDir,
                        patchTempDir,
                        patchDownloadDir,
                        preloadDir,
                        cdnRoots,
                        patchBaseUrl,
                        groupIndex,
                        group,
                        diffResource,
                        throttleContext,
                        delta => ReportPatchDelta(delta),
                        () => isGroupSecurityFailure = true,
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (InvalidDataException ex) when (isGroupSecurityFailure)
                {
                    throw new PatchSecurityViolationException(ex.Message, ex);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException or AggregateException)
                {
                    if (HPatchZNative.IsLikelySourceDataMismatch(ex))
                    {
                        PgrLog.Warn(ex, "Patch group '{0}' failed due to source data mismatch; scheduling fallback download from resource.json.", group.DiffRelativeKey);
                    }
                    else
                    {
                        PgrLog.Warn(ex, "Patch group '{0}' failed; scheduling fallback download from resource.json.", group.DiffRelativeKey);
                    }
                }

                if (!groupSucceeded)
                {
                    if (group.DstFiles.Count == 0)
                    {
                        fullFallbackRequired = true;
                    }
                    else
                    {
                        foreach (ValidatedPatchFileRef dst in group.DstFiles)
                        {
                            failedTargetKeys.Add(dst.RelativeKey);
                        }
                    }
                }

                completedCount++;
                ReportProgress(progressDelegate, Math.Clamp(Volatile.Read(ref completedBytes), 0L, Math.Max(totalBytes, 1L)), Math.Max(totalBytes, 1L), completedCount, Math.Max(totalCount, 1), 1, 2);
            }

            // 2. Extract .krzip entries safely and swap atomically
            for (int zipIndex = 0; zipIndex < archiveResources.Count; zipIndex++)
            {
                token.ThrowIfCancellationRequested();
                ValidatedPatchResource zipRes = archiveResources[zipIndex];

                bool isSecurityFailure = false;
                try
                {
                    await ApplyKrZipResourceAsync(
                        installDir,
                        patchTempDir,
                        patchDownloadDir,
                        preloadDir,
                        cdnRoots,
                        patchBaseUrl,
                        zipIndex,
                        zipRes,
                        throttleContext,
                        delta => ReportPatchDelta(delta),
                        () => isSecurityFailure = true,
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (PatchSecurityViolationException)
                {
                    throw;
                }
                catch (InvalidDataException ex) when (isSecurityFailure)
                {
                    throw new PatchSecurityViolationException(ex.Message, ex);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    PgrLog.Warn(ex, "Failed to apply .krzip archive '{0}'; falling back to resource.json sync.", zipRes.RelativeKey);
                    fullFallbackRequired = true;
                }

                completedCount++;
                ReportProgress(progressDelegate, Math.Clamp(Volatile.Read(ref completedBytes), 0L, Math.Max(totalBytes, 1L)), Math.Max(totalBytes, 1L), completedCount, Math.Max(totalCount, 1), 1, 2);
            }

            // 3. Apply direct resource[] files (non-diff, non-krzip)
            for (int directIndex = 0; directIndex < directResources.Count; directIndex++)
            {
                token.ThrowIfCancellationRequested();
                ValidatedPatchResource directRes = directResources[directIndex];

                try
                {
                    await ApplyDirectPatchResourceAsync(
                        installDir,
                        patchTempDir,
                        preloadDir,
                        cdnRoots,
                        patchBaseUrl,
                        directIndex,
                        directRes,
                        throttleContext,
                        delta => ReportPatchDelta(delta),
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    PgrLog.Warn(ex, "Failed to apply patch resource '{0}'; scheduling fallback.", directRes.RelativeKey);
                    failedTargetKeys.Add(directRes.RelativeKey);
                }

                completedCount++;
                ReportProgress(progressDelegate, Math.Clamp(Volatile.Read(ref completedBytes), 0L, Math.Max(totalBytes, 1L)), Math.Max(totalBytes, 1L), completedCount, Math.Max(totalCount, 1), 1, 2);
            }
        }
        finally
        {
            SpeedLimiterService.FreeServiceContext(throttleContext);
        }

        // 4. Fallback to resource.json for any failed files or full fallback
        if (fullFallbackRequired || failedTargetKeys.Count > 0)
        {
            (IReadOnlyList<string> fallbackCdns, string fallbackBasePath, List<ValidatedResourceItem> allTargetItems) =
                await LoadAndValidateChannelResourcesAsync(installDir, preload: false, token).ConfigureAwait(false);

            List<ValidatedResourceItem> fallbackItems;
            if (fullFallbackRequired)
            {
                fallbackItems = allTargetItems;
            }
            else
            {
                fallbackItems = new List<ValidatedResourceItem>(failedTargetKeys.Count);
                foreach (ValidatedResourceItem item in allTargetItems)
                {
                    if (failedTargetKeys.Contains(item.RelativeKey))
                    {
                        fallbackItems.Add(item);
                    }
                }

                if (fallbackItems.Count < failedTargetKeys.Count)
                {
                    // Some failed keys were absent from filtered subset; sync full manifest to guarantee consistency.
                    fallbackItems = allTargetItems;
                }
            }

            await SyncResourceItemsAsync(
                installDir,
                preloadDir,
                fallbackCdns,
                fallbackBasePath,
                fallbackItems,
                removeStaleTrackedFiles: fullFallbackRequired,
                finalizeVersion: false,
                isUpdate: true,
                progressDelegate,
                progressStateDelegate,
                token).ConfigureAwait(false);
        }

        // 5. Delete obsolete files declared in deleteFiles[] (already path-validated upfront)
        foreach (ValidatedDeleteTarget del in plan.DeleteTargets)
        {
            token.ThrowIfCancellationRequested();

            DeleteFileIfExists(del.FullPath);
            DeleteFileIfExists(del.FullPath + PartialDownloadExtension);
            PruneEmptyParentDirectories(del.FullPath, installDir);
            _hashCache.Remove(del.RelativeKey);
        }

        _hashCache.Save();
        FinalizeInstalledVersionConfig(installDir, isUpdate: true);

        ReportProgress(progressDelegate, Math.Max(totalBytes, 1L), Math.Max(totalBytes, 1L), Math.Max(totalCount, 1), Math.Max(totalCount, 1), 2, 2);
        ReportProgressState(progressStateDelegate, InstallProgressState.Completed);

        void ReportPatchDelta(long delta)
        {
            if (delta == 0)
            {
                return;
            }

            long updated = Interlocked.Add(ref completedBytes, delta);
            long denom = Math.Max(totalBytes, 1L);
            ReportProgress(progressDelegate, Math.Clamp(updated, 0L, denom), denom, completedCount, Math.Max(totalCount, 1), 1, 2);
        }
    }

    private async Task<bool> TryApplyGroupPatchAsync(
        string installDir,
        string patchTempDir,
        string patchDownloadDir,
        string? preloadDir,
        IReadOnlyList<string> cdnRoots,
        string patchBaseUrl,
        int groupIndex,
        ValidatedPatchGroup group,
        ValidatedPatchResource? diffResource,
        nint throttleContext,
        Action<long> onBytesDelta,
        Action markSecurityFailure,
        CancellationToken token)
    {
        long diffExpectedSize = diffResource is not null
            ? (long)Math.Min(diffResource.Entry.Size, (ulong)long.MaxValue)
            : 0L;
        string? diffExpectedMd5 = diffResource?.Entry.Md5;
        string? fromFolder = diffResource?.Entry.FromFolder;
        KuroChunkInfo[]? chunkInfos = diffResource?.Entry.ChunkInfos;

        if (await AreGroupDestinationsValidAsync(group, token).ConfigureAwait(false))
        {
            if (diffExpectedSize > 0)
            {
                onBytesDelta(diffExpectedSize);
            }

            return true;
        }

        string stagedDiffPath = SafePathValidator.ResolveSafePath(patchDownloadDir, group.DiffRelativeKey);
        string? preloadedDiff = await TryGetValidPreloadedFileAsync(
            preloadDir,
            group.DiffRelativeKey,
            diffExpectedSize,
            diffExpectedMd5,
            token).ConfigureAwait(false);

        if (preloadedDiff is not null)
        {
            stagedDiffPath = preloadedDiff;
            if (diffExpectedSize > 0)
            {
                onBytesDelta(diffExpectedSize);
            }
        }
        else if (diffResource is not null &&
                 await VerifyDownloadedFileAsync(stagedDiffPath, diffExpectedSize, diffExpectedMd5, chunkInfos, token).ConfigureAwait(false))
        {
            if (diffExpectedSize > 0)
            {
                onBytesDelta(diffExpectedSize);
            }
        }
        else
        {
            string relativeUrl = ResolveEntryRelativeUrl(patchBaseUrl, group.DiffRelativeKey, fromFolder);
            if (diffResource is not null)
            {
                await DownloadFileWithResumeAsync(
                    cdnRoots,
                    relativeUrl,
                    stagedDiffPath,
                    diffExpectedSize,
                    diffExpectedMd5,
                    chunkInfos,
                    throttleContext,
                    onBytesDelta,
                    token).ConfigureAwait(false);
            }
            else
            {
                await DownloadUnlistedFileAsync(
                    cdnRoots,
                    relativeUrl,
                    stagedDiffPath,
                    throttleContext,
                    onBytesDelta,
                    token).ConfigureAwait(false);
            }
        }

        // Validate source files on disk before invoking HPatchZ
        long sourceTotalBytes = 0;
        foreach (ValidatedPatchFileRef src in group.SrcFiles)
        {
            long expectedSrcSize = (long)Math.Min(src.Size, (ulong)long.MaxValue);
            bool srcValid = await IsExistingFileValidAsync(
                src.RelativeKey,
                src.FullPath,
                expectedSrcSize,
                src.Md5,
                token).ConfigureAwait(false);

            if (!srcValid)
            {
                return false;
            }

            sourceTotalBytes += new FileInfo(src.FullPath).Length;
        }

        DiffOldSizeInfo oldSizeInfo;
        bool isDirectoryDiff;
        try
        {
            oldSizeInfo = HPatchZNative.GetExpectedOldSizeInfo(stagedDiffPath);
            isDirectoryDiff = HPatchZNative.IsDirectoryDiff(stagedDiffPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or NotSupportedException or EndOfStreamException)
        {
            PgrLog.Warn(ex, "Corrupt or unreadable HDiff header in '{0}'.", stagedDiffPath);
            return false;
        }

        if (group.SrcFiles.Count > 0 &&
            oldSizeInfo.DiffOldSize >= 0 &&
            sourceTotalBytes != oldSizeInfo.DiffOldSize &&
            (oldSizeInfo.SameFilePairSize <= 0 || sourceTotalBytes != oldSizeInfo.TotalOldSize))
        {
            return false;
        }

        string groupTempRoot = Path.Combine(patchTempDir, $"group_{groupIndex}");
        string stagedOutputDir = Path.Combine(groupTempRoot, "out");

        if (!isDirectoryDiff)
        {
            if (group.SrcFiles.Count != 1 || group.DstFiles.Count != 1)
            {
                return false;
            }

            Directory.CreateDirectory(stagedOutputDir);
            ValidatedPatchFileRef src = group.SrcFiles[0];
            ValidatedPatchFileRef dst = group.DstFiles[0];
            string stagedOutFile = SafePathValidator.ResolveSafePath(stagedOutputDir, dst.RelativeKey);

            HPatchZNative.ApplyPatch(src.FullPath, stagedDiffPath, stagedOutFile, token);
        }
        else
        {
            HPatchZNative.ApplyDirPatch(
                installDir,
                stagedDiffPath,
                stagedOutputDir,
                writeBytesDelegate: null,
                onPathSecurityViolation: markSecurityFailure,
                token: token);
        }

        var swapOps = new List<SwapFileOperation>();
        var verifiedMeta = new List<(string RelativeKey, string DestinationPath, string VerifiedMd5, long Size)>();

        if (group.DstFiles.Count > 0)
        {
            foreach (ValidatedPatchFileRef dst in group.DstFiles)
            {
                token.ThrowIfCancellationRequested();

                string stagedOutFile = SafePathValidator.ResolveSafePath(stagedOutputDir, dst.RelativeKey);
                long expectedOutSize = (long)Math.Min(dst.Size, (ulong)long.MaxValue);

                if (!await VerifyPatchedOutputAsync(stagedOutFile, expectedOutSize, dst.Md5, token).ConfigureAwait(false))
                {
                    return false;
                }

                string verifiedMd5 = !string.IsNullOrWhiteSpace(dst.Md5)
                    ? dst.Md5.Trim().ToLowerInvariant()
                    : await ComputeFileMd5HexAsync(stagedOutFile, token).ConfigureAwait(false);

                swapOps.Add(new SwapFileOperation(stagedOutFile, dst.FullPath));
                verifiedMeta.Add((dst.RelativeKey, dst.FullPath, verifiedMd5, new FileInfo(stagedOutFile).Length));
            }
        }
        else
        {
            foreach (string stagedOutFile in Directory.EnumerateFiles(stagedOutputDir, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(stagedOutputDir, stagedOutFile);
                string normalizedKey = SafePathValidator.NormalizeRelativeKey(relative);
                string destPath = SafePathValidator.ResolveSafePath(installDir, normalizedKey);
                string verifiedMd5 = await ComputeFileMd5HexAsync(stagedOutFile, token).ConfigureAwait(false);

                swapOps.Add(new SwapFileOperation(stagedOutFile, destPath));
                verifiedMeta.Add((normalizedKey, destPath, verifiedMd5, new FileInfo(stagedOutFile).Length));
            }
        }

        AtomicSwapBatchWithRollback(swapOps, OnBeforeSwapDestinationMove);

        foreach ((string relKey, string destPath, string md5, long size) in verifiedMeta)
        {
            var fi = new FileInfo(destPath);
            _hashCache.SetVerifiedMd5(relKey, size, fi.LastWriteTimeUtc.Ticks, md5);
        }

        return true;
    }

    private async Task ApplyKrZipResourceAsync(
        string installDir,
        string patchTempDir,
        string patchDownloadDir,
        string? preloadDir,
        IReadOnlyList<string> cdnRoots,
        string patchBaseUrl,
        int zipIndex,
        ValidatedPatchResource zipRes,
        nint throttleContext,
        Action<long> onBytesDelta,
        Action markSecurityFailure,
        CancellationToken token)
    {
        long expectedSize = (long)Math.Min(zipRes.Entry.Size, (ulong)long.MaxValue);
        string stagedZipPath = SafePathValidator.ResolveSafePath(patchDownloadDir, zipRes.RelativeKey);

        string? preloadedZip = await TryGetValidPreloadedFileAsync(
            preloadDir,
            zipRes.RelativeKey,
            expectedSize,
            zipRes.Entry.Md5,
            token).ConfigureAwait(false);

        if (preloadedZip is not null)
        {
            stagedZipPath = preloadedZip;
            if (expectedSize > 0)
            {
                onBytesDelta(expectedSize);
            }
        }
        else if (await VerifyDownloadedFileAsync(stagedZipPath, expectedSize, zipRes.Entry.Md5, zipRes.Entry.ChunkInfos, token).ConfigureAwait(false))
        {
            if (expectedSize > 0)
            {
                onBytesDelta(expectedSize);
            }
        }
        else
        {
            string relativeUrl = ResolveEntryRelativeUrl(patchBaseUrl, zipRes.RelativeKey, zipRes.Entry.FromFolder);
            await DownloadFileWithResumeAsync(
                cdnRoots,
                relativeUrl,
                stagedZipPath,
                expectedSize,
                zipRes.Entry.Md5,
                zipRes.Entry.ChunkInfos,
                throttleContext,
                onBytesDelta,
                token).ConfigureAwait(false);
        }

        string extractRoot = Path.Combine(patchTempDir, $"krzip_{zipIndex}");
        Directory.CreateDirectory(extractRoot);

        using ZipArchive archive = ZipFile.OpenRead(stagedZipPath);
        var entriesToExtract = new List<(ZipArchiveEntry Entry, string StagedOutPath, string InstallDestPath, string RelativeKey)>();

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.Name) &&
                (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
            {
                continue;
            }

            if (!SafePathValidator.TryResolveSafePath(extractRoot, entry.FullName, out string stagedOutPath) ||
                !SafePathValidator.TryResolveSafePath(installDir, entry.FullName, out string installDestPath))
            {
                markSecurityFailure();
                throw new PatchSecurityViolationException($"Archive '{zipRes.RelativeKey}' contains unsafe entry path '{entry.FullName}'.");
            }

            string normalizedKey = SafePathValidator.NormalizeRelativeKey(entry.FullName);
            entriesToExtract.Add((entry, stagedOutPath, installDestPath, normalizedKey));
        }

        var swapOps = new List<SwapFileOperation>(entriesToExtract.Count);
        var extractedMeta = new List<(string RelativeKey, string DestPath, string Md5, long Size)>(entriesToExtract.Count);

        foreach ((ZipArchiveEntry entry, string stagedOutPath, string installDestPath, string normalizedKey) in entriesToExtract)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(stagedOutPath)!);
            entry.ExtractToFile(stagedOutPath, overwrite: true);

            string md5 = await ComputeFileMd5HexAsync(stagedOutPath, token).ConfigureAwait(false);
            long size = new FileInfo(stagedOutPath).Length;
            swapOps.Add(new SwapFileOperation(stagedOutPath, installDestPath));
            extractedMeta.Add((normalizedKey, installDestPath, md5, size));
        }

        AtomicSwapBatchWithRollback(swapOps, OnBeforeSwapDestinationMove);

        foreach ((string relKey, string destPath, string md5, long size) in extractedMeta)
        {
            var fi = new FileInfo(destPath);
            _hashCache.SetVerifiedMd5(relKey, size, fi.LastWriteTimeUtc.Ticks, md5);
        }
    }

    private async Task ApplyDirectPatchResourceAsync(
        string installDir,
        string patchTempDir,
        string? preloadDir,
        IReadOnlyList<string> cdnRoots,
        string patchBaseUrl,
        int directIndex,
        ValidatedPatchResource directRes,
        nint throttleContext,
        Action<long> onBytesDelta,
        CancellationToken token)
    {
        long expectedSize = (long)Math.Min(directRes.Entry.Size, (ulong)long.MaxValue);
        if (await IsExistingFileValidAsync(directRes.RelativeKey, directRes.FullPath, expectedSize, directRes.Entry.Md5, token).ConfigureAwait(false))
        {
            if (expectedSize > 0)
            {
                onBytesDelta(expectedSize);
            }

            return;
        }

        string directTmpRoot = Path.Combine(patchTempDir, $"direct_{directIndex}");
        string stagedPath = SafePathValidator.ResolveSafePath(directTmpRoot, directRes.RelativeKey);
        Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);

        string? preloadedFile = await TryGetValidPreloadedFileAsync(
            preloadDir,
            directRes.RelativeKey,
            expectedSize,
            directRes.Entry.Md5,
            token).ConfigureAwait(false);

        if (preloadedFile is not null)
        {
            File.Copy(preloadedFile, stagedPath, overwrite: true);
            if (expectedSize > 0)
            {
                onBytesDelta(expectedSize);
            }
        }
        else if (await VerifyDownloadedFileAsync(stagedPath, expectedSize, directRes.Entry.Md5, directRes.Entry.ChunkInfos, token).ConfigureAwait(false))
        {
            if (expectedSize > 0)
            {
                onBytesDelta(expectedSize);
            }
        }
        else
        {
            string relativeUrl = ResolveEntryRelativeUrl(patchBaseUrl, directRes.RelativeKey, directRes.Entry.FromFolder);
            await DownloadFileWithResumeAsync(
                cdnRoots,
                relativeUrl,
                stagedPath,
                expectedSize,
                directRes.Entry.Md5,
                directRes.Entry.ChunkInfos,
                throttleContext,
                onBytesDelta,
                token).ConfigureAwait(false);
        }

        AtomicSwapBatchWithRollback([new SwapFileOperation(stagedPath, directRes.FullPath)], OnBeforeSwapDestinationMove);

        var fi = new FileInfo(directRes.FullPath);
        string verifiedMd5 = !string.IsNullOrWhiteSpace(directRes.Entry.Md5)
            ? directRes.Entry.Md5.Trim().ToLowerInvariant()
            : await ComputeFileMd5HexAsync(directRes.FullPath, token).ConfigureAwait(false);
        _hashCache.SetVerifiedMd5(directRes.RelativeKey, fi.Length, fi.LastWriteTimeUtc.Ticks, verifiedMd5);
    }

    private async Task SyncFullResourcesForUpdateAsync(
        string installDir,
        string? preloadDir,
        bool removeStaleTrackedFiles,
        InstallProgressDelegate? progressDelegate,
        InstallProgressStateDelegate? progressStateDelegate,
        CancellationToken token)
    {
        (IReadOnlyList<string> cdnRoots, string basePath, List<ValidatedResourceItem> items) =
            await LoadAndValidateChannelResourcesAsync(installDir, preload: false, token).ConfigureAwait(false);

        await SyncResourceItemsAsync(
            installDir,
            preloadDir,
            cdnRoots,
            basePath,
            items,
            removeStaleTrackedFiles,
            finalizeVersion: true,
            isUpdate: true,
            progressDelegate,
            progressStateDelegate,
            token).ConfigureAwait(false);
    }

    internal async Task DownloadUnlistedFileAsync(
        IReadOnlyList<string> cdnRoots,
        string relativeUrl,
        string destinationPath,
        nint throttleContext,
        Action<long>? onBytesDelta,
        CancellationToken token)
    {
        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempPartPath = destinationPath + PartialDownloadExtension;
        DeleteFileIfExists(tempPartPath);

        HttpClient client = GetDownloadHttpClient();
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
                long bytesReportedThisAttempt = 0;
                long? expectedContentLength = null;

                try
                {
                    await using (var targetStream = new FileStream(
                        tempPartPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        DownloadBufferSize,
                        useAsync: true))
                    {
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
                                if (bytesReportedThisAttempt > 0)
                                {
                                    onBytesDelta?.Invoke(-bytesReportedThisAttempt);
                                    bytesReportedThisAttempt = 0;
                                }

                                targetStream.SetLength(0);
                                targetStream.Position = 0;
                                HttpResponseMessage response = await client
                                    .GetAsync(targetUri, HttpCompletionOption.ResponseHeadersRead, attemptToken)
                                    .ConfigureAwait(false);
                                if (!response.IsSuccessStatusCode)
                                {
                                    System.Net.HttpStatusCode statusCode = response.StatusCode;
                                    string bodyPreview = await ReadBoundedErrorPreviewAsync(response, attemptToken).ConfigureAwait(false);
                                    response.Dispose();
                                    PgrLog.Warn("Download GET failed HTTP {0} for '{1}'. Body preview: {2}", (int)statusCode, targetUri, bodyPreview);
                                    throw new HttpRequestException(
                                        $"Download failed with HTTP {(int)statusCode} for '{targetUri}'.",
                                        null,
                                        statusCode);
                                }

                                expectedContentLength = response.Content.Headers.ContentLength;
                                Stream contentStream = await response.Content.ReadAsStreamAsync(attemptToken).ConfigureAwait(false);
                                return new ResponseOwnedStream(response, contentStream);
                            },
                            targetStream,
                            options);

                        await copyTask.StartTaskAsync(
                            read =>
                            {
                                bytesReportedThisAttempt += read;
                                onBytesDelta?.Invoke(read);
                            },
                            token).ConfigureAwait(false);

                        await targetStream.FlushAsync(token).ConfigureAwait(false);

                        if (expectedContentLength.HasValue && targetStream.Length != expectedContentLength.Value)
                        {
                            throw new InvalidDataException(
                                $"Incomplete download response from '{targetUri}': expected {expectedContentLength.Value} bytes, got {targetStream.Length}.");
                        }
                    }

                    File.Move(tempPartPath, destinationPath, overwrite: true);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
                {
                    if (bytesReportedThisAttempt > 0)
                    {
                        onBytesDelta?.Invoke(-bytesReportedThisAttempt);
                    }

                    lastException = ex;
                    DeleteFileIfExists(tempPartPath);
                }
            }
        }

        if (lastException is not null)
        {
            throw lastException;
        }

        throw new HttpRequestException($"Failed to download '{relativeUrl}' from all CDN roots.");
    }

    private static async Task<bool> VerifyPatchedOutputAsync(
        string filePath,
        long expectedSize,
        string? expectedMd5,
        CancellationToken token)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        var fi = new FileInfo(filePath);
        if (expectedSize >= 0 && fi.Length != expectedSize)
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

        return true;
    }

    private static async Task<string?> TryGetValidPreloadedFileAsync(
        string? preloadDir,
        string relativeKey,
        long expectedSize,
        string? expectedMd5,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(preloadDir) || !Directory.Exists(preloadDir))
        {
            return null;
        }

        if (!SafePathValidator.TryResolveSafePath(preloadDir, relativeKey, out string stagedPath) ||
            !File.Exists(stagedPath))
        {
            return null;
        }

        var fi = new FileInfo(stagedPath);
        if (expectedSize > 0 && fi.Length != expectedSize)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(expectedMd5))
        {
            string actualMd5 = await ComputeFileMd5HexAsync(stagedPath, token).ConfigureAwait(false);
            if (!string.Equals(actualMd5, expectedMd5.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return stagedPath;
    }

    private static ValidatedPatchPlan ValidatePatchIndexPaths(
        string installDir,
        string patchDownloadDir,
        KuroPatchIndex patchIndex)
    {
        var resources = new List<ValidatedPatchResource>();
        if (patchIndex.Resource is not null)
        {
            foreach (KuroResourceEntry? entry in patchIndex.Resource)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Dest))
                {
                    throw new InvalidDataException("Patch manifest resource entry has an empty destination path.");
                }

                string normalizedKey = SafePathValidator.NormalizeRelativeKey(entry.Dest);
                string fullPath = SafePathValidator.ResolveSafePath(installDir, entry.Dest);
                resources.Add(new ValidatedPatchResource(normalizedKey, fullPath, entry));
            }
        }

        var deleteTargets = new List<ValidatedDeleteTarget>();
        if (patchIndex.DeleteFiles is not null)
        {
            foreach (KuroPatchDeleteEntry? del in patchIndex.DeleteFiles)
            {
                if (del is null || string.IsNullOrWhiteSpace(del.Dest))
                {
                    throw new InvalidDataException("Patch manifest deleteFiles entry has an empty destination path.");
                }

                string normalizedKey = SafePathValidator.NormalizeRelativeKey(del.Dest);
                string fullPath = SafePathValidator.ResolveSafePath(installDir, del.Dest);
                deleteTargets.Add(new ValidatedDeleteTarget(normalizedKey, fullPath));
            }
        }

        var groups = new List<ValidatedPatchGroup>();
        if (patchIndex.GroupInfos is not null)
        {
            foreach (KuroPatchGroupInfo? group in patchIndex.GroupInfos)
            {
                if (group is null || string.IsNullOrWhiteSpace(group.Dest))
                {
                    throw new InvalidDataException("Patch manifest groupInfos entry has an empty destination path.");
                }

                string diffKey = SafePathValidator.NormalizeRelativeKey(group.Dest);
                _ = SafePathValidator.ResolveSafePath(patchDownloadDir, group.Dest);

                var srcFiles = new List<ValidatedPatchFileRef>();
                if (group.SrcFiles is not null)
                {
                    foreach (KuroPatchFileRef? src in group.SrcFiles)
                    {
                        if (src is null || string.IsNullOrWhiteSpace(src.Dest))
                        {
                            throw new InvalidDataException("Patch manifest groupInfos srcFiles entry has an empty destination path.");
                        }

                        string key = SafePathValidator.NormalizeRelativeKey(src.Dest);
                        string fullPath = SafePathValidator.ResolveSafePath(installDir, src.Dest);
                        srcFiles.Add(new ValidatedPatchFileRef(key, fullPath, src.Md5, src.Size));
                    }
                }

                var dstFiles = new List<ValidatedPatchFileRef>();
                if (group.DstFiles is not null)
                {
                    foreach (KuroPatchFileRef? dst in group.DstFiles)
                    {
                        if (dst is null || string.IsNullOrWhiteSpace(dst.Dest))
                        {
                            throw new InvalidDataException("Patch manifest groupInfos dstFiles entry has an empty destination path.");
                        }

                        string key = SafePathValidator.NormalizeRelativeKey(dst.Dest);
                        string fullPath = SafePathValidator.ResolveSafePath(installDir, dst.Dest);
                        dstFiles.Add(new ValidatedPatchFileRef(key, fullPath, dst.Md5, dst.Size));
                    }
                }

                groups.Add(new ValidatedPatchGroup(diffKey, srcFiles, dstFiles));
            }
        }

        return new ValidatedPatchPlan(resources, deleteTargets, groups);
    }

    private static long ComputePatchWorkTotalBytes(ValidatedPatchPlan plan)
    {
        ulong sum = 0;
        foreach (ValidatedPatchResource res in plan.Resources)
        {
            sum += res.Entry.Size;
        }

        return (long)Math.Min(sum, (ulong)long.MaxValue);
    }

    private static bool IsKrZipPath(string path) =>
        path.EndsWith(".krzip", StringComparison.OrdinalIgnoreCase);

    private static bool IsDiffArchivePath(string path) =>
        path.EndsWith(".krpdiff", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".krdiff", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".hdiff", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".hp", StringComparison.OrdinalIgnoreCase);

    private static string BuildPatchStateTag(
        GameVersion currentVersion,
        string? targetVersionDir,
        string patchIndexRelativePath)
    {
        string source = currentVersion != GameVersion.Empty
            ? PgrVersionComparer.ToNormalizedString(currentVersion)
            : string.Empty;
        string target = targetVersionDir ?? string.Empty;
        string indexPath = patchIndexRelativePath.Trim().Replace('\\', '/');
        return $"{source}|{target}|{indexPath}";
    }

    private static bool TryReadPatchStateTag(string patchTempDir, out string? existingTag)
    {
        string patchStatePath = Path.Combine(patchTempDir, PatchStateMarkerFileName);
        if (!File.Exists(patchStatePath))
        {
            existingTag = null;
            return false;
        }

        try
        {
            existingTag = File.ReadAllText(patchStatePath).Trim();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PgrLog.Warn(ex, "Failed to read patch state marker '{0}'.", patchStatePath);
            existingTag = string.Empty;
            return true;
        }
    }

    private static void PreparePatchTempDirectory(
        string patchTempDir,
        string patchDownloadDir,
        string expectedPatchTag)
    {
        if (Directory.Exists(patchTempDir) &&
            TryReadPatchStateTag(patchTempDir, out string? existingTag) &&
            string.Equals(existingTag, expectedPatchTag, StringComparison.Ordinal))
        {
            foreach (string subDir in Directory.EnumerateDirectories(patchTempDir))
            {
                string dirName = Path.GetFileName(subDir);
                if (dirName.StartsWith("group_", StringComparison.OrdinalIgnoreCase) ||
                    dirName.StartsWith("krzip_", StringComparison.OrdinalIgnoreCase))
                {
                    CleanupDirectoryIfExists(subDir);
                }
            }

            Directory.CreateDirectory(patchDownloadDir);
            return;
        }

        CleanupDirectoryIfExists(patchTempDir);
        Directory.CreateDirectory(patchDownloadDir);
        File.WriteAllText(Path.Combine(patchTempDir, PatchStateMarkerFileName), expectedPatchTag);
    }

    private async Task<bool> AreGroupDestinationsValidAsync(
        ValidatedPatchGroup group,
        CancellationToken token)
    {
        if (group.DstFiles.Count == 0)
        {
            return false;
        }

        foreach (ValidatedPatchFileRef dst in group.DstFiles)
        {
            if (string.IsNullOrWhiteSpace(dst.Md5))
            {
                return false;
            }

            long expectedDstSize = (long)Math.Min(dst.Size, (ulong)long.MaxValue);
            if (!await IsExistingFileValidAsync(dst.RelativeKey, dst.FullPath, expectedDstSize, dst.Md5, token).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    private static void CleanupDirectoryIfExists(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            Directory.Delete(directoryPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PgrLog.Warn(ex, "Failed to clean up temporary directory '{0}'.", directoryPath);
        }
    }

    private sealed record ValidatedPatchResource(
        string RelativeKey,
        string FullPath,
        KuroResourceEntry Entry);

    private sealed record ValidatedDeleteTarget(
        string RelativeKey,
        string FullPath);

    private sealed record ValidatedPatchFileRef(
        string RelativeKey,
        string FullPath,
        string? Md5,
        ulong Size);

    private sealed record ValidatedPatchGroup(
        string DiffRelativeKey,
        List<ValidatedPatchFileRef> SrcFiles,
        List<ValidatedPatchFileRef> DstFiles);

    private sealed record ValidatedPatchPlan(
        List<ValidatedPatchResource> Resources,
        List<ValidatedDeleteTarget> DeleteTargets,
        List<ValidatedPatchGroup> Groups);
}
