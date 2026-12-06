using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Utils;
using Microsoft.Win32;

namespace Hi3Helper.Plugin.PGR.Management;

[GeneratedComClass]
internal partial class PgrGameManager : GameManagerBase, IDisposable
{
    private const string LauncherDownloadConfigFileName = "launcherDownloadConfig.json";
    internal const string InstallingMarkerFileName = ".pgr_installing";

    private static readonly string[] RegistryMatchKeywords =
    [
        "Punishing",
        "PGR",
        "战双",
        "KRInstall",
        "kurogame"
    ];

    private readonly Func<HttpClient>? _externalHttpClientProvider;
    private HttpClient? _ownedHttpClient;
    private bool _disposed;
    private long _disposeEpoch;
    private long _cacheGeneration;

    internal bool IsInstanceDisposed
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return _disposed;
            }
        }
    }

    internal long CacheGeneration => Volatile.Read(ref _cacheGeneration);

    internal HttpClient? CurrentHttpClient => IsInstanceDisposed ? null : GetLiveHttpClient();

    internal PgrRegionDefinition Region { get; }

    internal PgrPluginSettingsStore SettingsStore { get; }

    internal KuroApiClient ApiClient { get; }

    internal KuroIndexResponse? CachedIndex { get; private set; }

    internal IReadOnlyList<string> ActiveCdnRoots { get; private set; } = [];

    internal string? CanonicalTargetVersionString { get; private set; }

    internal string? CanonicalPreloadVersionString { get; private set; }

    public PgrGameManager(
        PgrRegionDefinition region,
        PgrPluginSettingsStore settingsStore,
        HttpClient? httpClientOverride = null)
        : this(
            region,
            settingsStore,
            httpClientOverride is not null ? () => httpClientOverride : null)
    {
    }

    internal PgrGameManager(
        PgrRegionDefinition region,
        PgrPluginSettingsStore settingsStore,
        Func<HttpClient>? httpClientProvider)
    {
        Region = region ?? throw new ArgumentNullException(nameof(region));
        SettingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _externalHttpClientProvider = httpClientProvider;

        if (_externalHttpClientProvider is null)
        {
            _ownedHttpClient = CreateDefaultHttpClient();
        }

        ApiClient = new KuroApiClient(GetLiveHttpClient, Region, SettingsStore);
    }

    protected override HttpClient ApiResponseHttpClient
    {
        get => GetLiveHttpClient();
        set
        {
            using (ThisInstanceLock.EnterScope())
            {
                _ownedHttpClient = value;
            }
        }
    }

    protected override bool IsInstalled =>
        !string.IsNullOrEmpty(CurrentGameInstallPath) &&
        File.Exists(Path.Combine(CurrentGameInstallPath, "PGR.exe")) &&
        Directory.Exists(Path.Combine(CurrentGameInstallPath, "PGR_Data")) &&
        CurrentGameVersion != GameVersion.Empty &&
        !HasQuickIncompleteMarkers(CurrentGameInstallPath);

    protected override bool HasUpdate =>
        IsInstalled &&
        ApiGameVersion != GameVersion.Empty &&
        PgrVersionComparer.Compare(CurrentGameVersion, ApiGameVersion) < 0;

    protected override bool HasPreload =>
        IsInstalled &&
        ApiPreloadGameVersion != GameVersion.Empty &&
        PgrVersionComparer.Compare(CurrentGameVersion, ApiPreloadGameVersion) < 0;

    internal Task<int> InitializeAsync(CancellationToken token) => InitAsync(token);

    internal void Revive()
    {
        using (ThisInstanceLock.EnterScope())
        {
            _disposed = false;
            IsDisposed = false;
        }
    }

    internal Task<string?> FindExistingInstallPathInternalAsync(CancellationToken token) =>
        FindExistingInstallPathAsyncInner(token);

    internal void InvalidateCache()
    {
        using (ThisInstanceLock.EnterScope())
        {
            InvalidateCacheUnlocked();
        }
    }

    internal KuroGameConfigRef? FindPatchConfigForVersion(GameVersion installedVersion, bool preload)
    {
        if (installedVersion == GameVersion.Empty)
        {
            return null;
        }

        KuroIndexResponse? index = CachedIndex;
        if (index is null)
        {
            return null;
        }

        KuroChannelConfig? channel = preload ? index.Predownload : index.Default;
        KuroGameConfigRef[]? patchConfigs = channel?.Config?.PatchConfig;
        if (patchConfigs is null || patchConfigs.Length == 0)
        {
            return null;
        }

        foreach (KuroGameConfigRef? patch in patchConfigs)
        {
            if (patch is null || string.IsNullOrWhiteSpace(patch.Version))
            {
                continue;
            }

            if (PgrVersionComparer.TryParseGameVersion(patch.Version, out GameVersion patchVersion) &&
                PgrVersionComparer.Compare(patchVersion, installedVersion) == 0)
            {
                return patch;
            }
        }

        foreach (KuroGameConfigRef? patch in patchConfigs)
        {
            if (patch is null || string.IsNullOrWhiteSpace(patch.Version))
            {
                continue;
            }

            if (PgrVersionComparer.TryParseGameVersion(patch.Version, out GameVersion patchVersion) &&
                patchVersion.Major == installedVersion.Major &&
                patchVersion.Minor == installedVersion.Minor)
            {
                return patch;
            }
        }

        return null;
    }

    public override void LoadConfig()
    {
        if (string.IsNullOrWhiteSpace(CurrentGameInstallPath) ||
            IsIncompleteInstallDirectory(CurrentGameInstallPath))
        {
            CurrentGameVersion = GameVersion.Empty;
            return;
        }

        string? detectedVersion = UnityVersionReader.DetectInstalledVersion(CurrentGameInstallPath);
        CurrentGameVersion = PgrVersionComparer.TryParseGameVersion(detectedVersion, out GameVersion parsed)
            ? parsed
            : GameVersion.Empty;
    }

    public override void SaveConfig()
    {
        if (string.IsNullOrWhiteSpace(CurrentGameInstallPath))
        {
            return;
        }

        Directory.CreateDirectory(CurrentGameInstallPath);

        string versionString = CurrentGameVersion != GameVersion.Empty
            ? PgrVersionComparer.ToNormalizedString(CurrentGameVersion)
            : string.Empty;

        PgrPresetUserSettings settings = SettingsStore.GetPresetSettings(Region.ProfileName);
        string appId = !string.IsNullOrWhiteSpace(settings.AppIdOverride)
            ? settings.AppIdOverride.Trim()
            : Region.DefaultAppId;

        var config = new KuroLauncherDownloadConfig
        {
            Version = versionString,
            ReUseVersion = versionString,
            State = CurrentGameVersion != GameVersion.Empty ? "finish" : string.Empty,
            IsPreDownload = false,
            AppId = appId
        };

        string configPath = Path.Combine(CurrentGameInstallPath, LauncherDownloadConfigFileName);
        string tempPath = Path.Combine(
            CurrentGameInstallPath,
            $"{LauncherDownloadConfigFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(
                config,
                PgrJsonContext.Default.KuroLauncherDownloadConfig);

            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, configPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    public override void Free() => Dispose();

    public override void Dispose()
    {
        using (ThisInstanceLock.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IsDisposed = true;
            _disposeEpoch++;

            if (_externalHttpClientProvider is null)
            {
                _ownedHttpClient?.Dispose();
                _ownedHttpClient = null;
            }

            InvalidateCacheUnlocked();
        }

        GC.SuppressFinalize(this);
    }

    protected override async Task<int> InitAsync(CancellationToken token)
    {
        long epoch;
        using (ThisInstanceLock.EnterScope())
        {
            _disposed = false;
            IsDisposed = false;
            epoch = _disposeEpoch;
            if (CachedIndex is not null)
            {
                return 0;
            }
        }

        KuroIndexResponse index = await ApiClient.FetchGameIndexAsync(token).ConfigureAwait(false);

        using (ThisInstanceLock.EnterScope())
        {
            if (_disposeEpoch != epoch)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            CachedIndex = index;

            string[] cdnRoots = KuroApiClient.OrderCdnRoots(index.Default?.CdnList);
            if (cdnRoots.Length == 0 && index.Predownload?.CdnList is not null)
            {
                cdnRoots = KuroApiClient.OrderCdnRoots(index.Predownload.CdnList);
            }

            ActiveCdnRoots = cdnRoots;

            string? targetVersionString = !string.IsNullOrWhiteSpace(index.Default?.Version)
                ? index.Default.Version.Trim()
                : index.Default?.Config?.Version?.Trim();

            CanonicalTargetVersionString = targetVersionString;
            ApiGameVersion = PgrVersionComparer.TryParseGameVersion(targetVersionString, out GameVersion apiVersion)
                ? apiVersion
                : GameVersion.Empty;

            string? preloadVersionString = !string.IsNullOrWhiteSpace(index.Predownload?.Version)
                ? index.Predownload.Version.Trim()
                : index.Predownload?.Config?.Version?.Trim();

            if (PgrVersionComparer.TryParseGameVersion(preloadVersionString, out GameVersion preloadVersion) &&
                (ApiGameVersion == GameVersion.Empty || PgrVersionComparer.Compare(preloadVersion, ApiGameVersion) > 0))
            {
                ApiPreloadGameVersion = preloadVersion;
                CanonicalPreloadVersionString = preloadVersionString;
            }
            else
            {
                ApiPreloadGameVersion = GameVersion.Empty;
                CanonicalPreloadVersionString = null;
            }
        }

        return 0;
    }

    protected override void SetCurrentGameVersionInner(in GameVersion gameVersion)
    {
    }

    protected override void SetGamePathInner(string gamePath)
    {
        if (!string.IsNullOrWhiteSpace(gamePath))
        {
            CurrentGameInstallPath = gamePath.Trim();
        }

        LoadConfig();
    }

    protected override Task<string?> FindExistingInstallPathAsyncInner(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (CurrentGameInstallPath is not null && IsValidInstallDirectory(CurrentGameInstallPath))
        {
            return Task.FromResult<string?>(Path.GetFullPath(CurrentGameInstallPath));
        }

        if (OperatingSystem.IsWindows())
        {
            string? registryPath = ProbeWindowsRegistryInstallPath(token);
            if (registryPath is not null)
            {
                return Task.FromResult<string?>(registryPath);
            }
        }

        string? commonFolderPath = ProbeCommonInstallDirectories(token);
        return Task.FromResult(commonFolderPath);
    }

    internal static HttpClient CreateDefaultHttpClient() =>
        new PluginHttpClientBuilder()
            .SetAllowedDecompression(DecompressionMethods.None)
            .AllowRedirections()
            .AllowCookies()
            .Create();

    internal static bool IsValidInstallDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            return Directory.Exists(directoryPath) &&
                   File.Exists(Path.Combine(directoryPath, "PGR.exe")) &&
                   Directory.Exists(Path.Combine(directoryPath, "PGR_Data")) &&
                   !IsIncompleteInstallDirectory(directoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCheckQuickIncompleteMarkers(string directoryPath, out bool isIncomplete)
    {
        if (File.Exists(Path.Combine(directoryPath, InstallingMarkerFileName)))
        {
            isIncomplete = true;
            return true;
        }

        string downloadConfigPath = Path.Combine(directoryPath, LauncherDownloadConfigFileName);
        if (TryReadDownloadConfigState(downloadConfigPath, out string? configState))
        {
            isIncomplete = !string.IsNullOrWhiteSpace(configState) &&
                           !string.Equals(configState, "finish", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        isIncomplete = false;
        return false;
    }

    private static bool HasQuickIncompleteMarkers(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        try
        {
            return TryCheckQuickIncompleteMarkers(directoryPath, out bool isIncomplete) && isIncomplete;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsIncompleteInstallDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        try
        {
            if (TryCheckQuickIncompleteMarkers(directoryPath, out bool isIncomplete))
            {
                return isIncomplete;
            }

            foreach (string partialFile in Directory.EnumerateFiles(directoryPath, "*.pgrdl", SearchOption.AllDirectories))
            {
                if (!IsStagingOrPatchTempFile(directoryPath, partialFile))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryReadDownloadConfigState(string configPath, out string? state)
    {
        state = null;
        if (!File.Exists(configPath))
        {
            return false;
        }

        try
        {
            byte[] utf8 = File.ReadAllBytes(configPath);
            ReadOnlySpan<byte> payload = utf8;
            if (payload.StartsWith("\uFEFF"u8))
            {
                payload = payload[3..];
            }

            if (payload.IsEmpty)
            {
                return false;
            }

            KuroLauncherDownloadConfig? config = JsonSerializer.Deserialize(
                payload,
                PgrJsonContext.Default.KuroLauncherDownloadConfig);
            if (config is null)
            {
                return false;
            }

            state = config.State?.Trim();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsStagingOrPatchTempFile(string installRoot, string fullFilePath)
    {
        string relative = Path.GetRelativePath(installRoot, fullFilePath);
        return relative.StartsWith(".pgr_predownload", StringComparison.OrdinalIgnoreCase) ||
               relative.StartsWith(".pgr_patch_tmp", StringComparison.OrdinalIgnoreCase);
    }

    private HttpClient GetLiveHttpClient()
    {
        if (_externalHttpClientProvider is not null)
        {
            using (ThisInstanceLock.EnterScope())
            {
                _disposed = false;
                IsDisposed = false;
            }

            // Invoke provider outside ThisInstanceLock to avoid ChildLock -> PresetLock deadlock.
            return _externalHttpClientProvider();
        }

        using (ThisInstanceLock.EnterScope())
        {
            _disposed = false;
            IsDisposed = false;
            return _ownedHttpClient ??= CreateDefaultHttpClient();
        }
    }

    private void InvalidateCacheUnlocked()
    {
        Interlocked.Increment(ref _cacheGeneration);
        CachedIndex = null;
        ActiveCdnRoots = [];
        CanonicalTargetVersionString = null;
        CanonicalPreloadVersionString = null;
        ApiGameVersion = GameVersion.Empty;
        ApiPreloadGameVersion = GameVersion.Empty;
    }

    [SupportedOSPlatform("windows")]
    private string? ProbeWindowsRegistryInstallPath(CancellationToken token)
    {
        RegistryHive[] hives = [RegistryHive.CurrentUser, RegistryHive.LocalMachine];
        RegistryView[] views = [RegistryView.Registry64, RegistryView.Registry32];

        foreach (RegistryHive hive in hives)
        {
            foreach (RegistryView view in views)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                    string? found = ProbeUninstallSubkeys(baseKey, token)
                        ?? ProbeKuroDirectSubkeys(baseKey, token);
                    if (found is not null)
                    {
                        return found;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    PgrLog.Warn(ex, "Registry probe failed for {0}/{1}.", hive, view);
                }
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private string? ProbeUninstallSubkeys(RegistryKey baseKey, CancellationToken token)
    {
        using RegistryKey? uninstallKey = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
        if (uninstallKey is null)
        {
            return null;
        }

        foreach (string subkeyName in uninstallKey.GetSubKeyNames())
        {
            token.ThrowIfCancellationRequested();

            try
            {
                using RegistryKey? entryKey = uninstallKey.OpenSubKey(subkeyName, writable: false);
                if (entryKey is null)
                {
                    continue;
                }

                string? displayName = entryKey.GetValue("DisplayName") as string;
                string? publisher = entryKey.GetValue("Publisher") as string;
                string? installLocation = entryKey.GetValue("InstallLocation") as string;
                string? displayIcon = entryKey.GetValue("DisplayIcon") as string;
                string? uninstallString = entryKey.GetValue("UninstallString") as string;

                if (!MatchesPgrKeyword(subkeyName) &&
                    !MatchesPgrKeyword(displayName) &&
                    !MatchesPgrKeyword(publisher) &&
                    !MatchesPgrKeyword(installLocation))
                {
                    continue;
                }

                foreach (string? candidate in EnumerateInstallCandidates(installLocation, displayIcon, uninstallString))
                {
                    if (IsValidInstallDirectory(candidate))
                    {
                        return Path.GetFullPath(candidate!);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private string? ProbeKuroDirectSubkeys(RegistryKey baseKey, CancellationToken token)
    {
        string[] kuroSubkeys =
        [
            @"Software\kurogame\PGR",
            @"Software\KuroGame\Punishing Gray Raven",
            @"Software\KRInstall"
        ];

        string[] valueNames = ["InstallPath", "InstallLocation", "GamePath", "Path", "ExePath"];

        foreach (string subkeyPath in kuroSubkeys)
        {
            token.ThrowIfCancellationRequested();

            try
            {
                using RegistryKey? key = baseKey.OpenSubKey(subkeyPath, writable: false);
                if (key is null)
                {
                    continue;
                }

                foreach (string valueName in valueNames)
                {
                    if (key.GetValue(valueName) is string rawValue)
                    {
                        foreach (string candidate in ExpandDirectoryWithSubfolders(ExtractDirectoryFromPathOrCommand(rawValue)))
                        {
                            if (IsValidInstallDirectory(candidate))
                            {
                                return Path.GetFullPath(candidate);
                            }
                        }
                    }
                }

                foreach (string nestedName in key.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();

                    using RegistryKey? nested = key.OpenSubKey(nestedName, writable: false);
                    if (nested is null)
                    {
                        continue;
                    }

                    foreach (string valueName in valueNames)
                    {
                        if (nested.GetValue(valueName) is string rawValue)
                        {
                            foreach (string candidate in ExpandDirectoryWithSubfolders(ExtractDirectoryFromPathOrCommand(rawValue)))
                            {
                                if (IsValidInstallDirectory(candidate))
                                {
                                    return Path.GetFullPath(candidate);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
            }
        }

        return null;
    }

    private string? ProbeCommonInstallDirectories(CancellationToken token)
    {
        string[] relativeFolders =
        [
            Region.LauncherGameDirectoryName,
            Path.Combine(Region.LauncherGameDirectoryName, Region.LauncherGameDirectoryName),
            Path.Combine(Region.LauncherGameDirectoryName, "Punishing Gray Raven Game"),
            "PGR",
            Path.Combine("Games", Region.LauncherGameDirectoryName),
            Path.Combine("Games", "PGR"),
            Path.Combine("Kuro Game", Region.LauncherGameDirectoryName),
            "战双帕弥什",
            Path.Combine("Program Files", Region.LauncherGameDirectoryName),
            Path.Combine("Program Files (x86)", Region.LauncherGameDirectoryName),
            Path.Combine("Program Files", "Kuro Game", Region.LauncherGameDirectoryName)
        ];

        string[] specialRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        foreach (string specialRoot in specialRoots)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(specialRoot))
            {
                continue;
            }

            string[] specialCandidates =
            [
                Path.Combine(specialRoot, Region.LauncherGameDirectoryName),
                Path.Combine(specialRoot, "Kuro Game", Region.LauncherGameDirectoryName),
                Path.Combine(specialRoot, "PGR")
            ];

            foreach (string candidate in specialCandidates)
            {
                if (IsValidInstallDirectory(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (DriveInfo drive in drives)
        {
            token.ThrowIfCancellationRequested();

            bool isReadyFixed;
            try
            {
                isReadyFixed = drive.DriveType == DriveType.Fixed && drive.IsReady;
            }
            catch
            {
                isReadyFixed = false;
            }

            if (!isReadyFixed)
            {
                continue;
            }

            string root = drive.RootDirectory.FullName;
            foreach (string relative in relativeFolders)
            {
                token.ThrowIfCancellationRequested();
                string candidate = Path.Combine(root, relative);
                if (IsValidInstallDirectory(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private IEnumerable<string?> EnumerateInstallCandidates(
        string? installLocation,
        string? displayIcon,
        string? uninstallString)
    {
        foreach (string dir in ExpandDirectoryWithSubfolders(ExtractDirectoryFromPathOrCommand(installLocation)))
        {
            yield return dir;
        }

        foreach (string dir in ExpandDirectoryWithSubfolders(ExtractDirectoryFromPathOrCommand(displayIcon)))
        {
            yield return dir;
        }

        foreach (string dir in ExpandDirectoryWithSubfolders(ExtractDirectoryFromPathOrCommand(uninstallString)))
        {
            yield return dir;
        }
    }

    private IEnumerable<string> ExpandDirectoryWithSubfolders(string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            yield break;
        }

        yield return baseDir;
        yield return Path.Combine(baseDir, Region.LauncherGameDirectoryName);
        yield return Path.Combine(baseDir, "Punishing Gray Raven Game");
        yield return Path.Combine(baseDir, "PGR");

        string? parentDir = Path.GetDirectoryName(baseDir);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            yield return parentDir;
            yield return Path.Combine(parentDir, Region.LauncherGameDirectoryName);
        }
    }

    private static string? ExtractDirectoryFromPathOrCommand(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        string trimmed = rawValue.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote > 1)
            {
                trimmed = trimmed[1..closingQuote];
            }
        }
        else
        {
            int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx >= 0)
            {
                trimmed = trimmed[..(exeIdx + 4)];
            }
        }

        // Strip trailing icon index like ",0"
        int commaIdx = trimmed.LastIndexOf(',');
        if (commaIdx > 0 && int.TryParse(trimmed[(commaIdx + 1)..], out _))
        {
            trimmed = trimmed[..commaIdx];
        }

        trimmed = trimmed.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(trimmed);
        }

        return trimmed;
    }

    private static bool MatchesPgrKeyword(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (string keyword in RegistryMatchKeywords)
        {
            if (value.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
