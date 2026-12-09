using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.DiscordPresence;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.Core.UI.Settings;
using Hi3Helper.Plugin.Core.Update;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Tests.Infrastructure;
using Hi3Helper.Plugin.PGR.Utils;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

[Collection("PluginInstallerStaticCallbacks")]
public sealed class SettingsAndExportsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsDir;
    private readonly string _gameDir;

    public SettingsAndExportsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-settings-exports-tests-{Guid.NewGuid():N}");
        _settingsDir = Path.Combine(_tempDir, "settings");
        _gameDir = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_gameDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static HttpClient CreateNoAutoDecompressHttpClient() =>
        new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None
        });

    private sealed class TestExports : Exports
    {
        public bool CallIsGameRunningCore(
            GameManagerExtension.RunGameFromGameManagerContext context,
            out bool isGameRunning,
            out DateTime gameStartTime) =>
            IsGameRunningCore(context, out isGameRunning, out gameStartTime);

        public bool CallKillRunningGameCore(
            GameManagerExtension.RunGameFromGameManagerContext context,
            out bool wasGameRunning,
            out DateTime gameStartTime) =>
            KillRunningGameCore(context, out wasGameRunning, out gameStartTime);

        public bool CallGetCurrentDiscordPresenceInfoCore(
            DiscordPresenceExtension.DiscordPresenceContext context,
            out ulong presenceId,
            out string? largeIconUrl,
            out string? largeIconTooltip,
            out string? smallIconUrl,
            out string? smallIconTooltip) =>
            GetCurrentDiscordPresenceInfoCore(
                context,
                out presenceId,
                out largeIconUrl,
                out largeIconTooltip,
                out smallIconUrl,
                out smallIconTooltip);

        public GameSettingsPage CallGetGameSettingsPageCore(IPluginPresetConfig presetConfig) =>
            GetGameSettingsPageCore(presetConfig);

        public void CallSetGameSettingValueCore(IPluginPresetConfig presetConfig, string key, string value) =>
            SetGameSettingValueCore(presetConfig, key, value);

        public void CallApplyGameSettingsCore(IPluginPresetConfig presetConfig) =>
            ApplyGameSettingsCore(presetConfig);
    }

    private sealed class TestableSelfUpdate(PgrPluginSettingsStore store) : PgrPluginSelfUpdate(store)
    {
        public string[] GetConfiguredCdnUrls() => BaseCdnUrlSpan.ToArray();

        public HttpClient GetUpdateHttpClientForTest() => UpdateHttpClient;
    }

    [Fact]
    public unsafe void PgrPlugin_MetadataPresetsIconAndSelfUpdater_MatchSpecification()
    {
        using var plugin = new PgrPlugin();

        plugin.GetPluginName(out string name);
        plugin.GetPluginDescription(out string description);
        plugin.GetPluginAuthor(out string author);
        plugin.GetPluginCreationDate(out DateTime* creationDatePtr);
        plugin.GetPluginAppIconUrl(out string iconUrl);
        plugin.GetNotificationPosterUrl(out string posterUrl);
        plugin.GetPresetConfigCount(out int presetCount);
        plugin.GetPluginSelfUpdater(out IPluginSelfUpdate selfUpdater);
        plugin.GetPluginSelfUpdater(out IPluginSelfUpdate selfUpdaterAgain);

        Assert.Same(selfUpdater, selfUpdaterAgain);

        Assert.Equal("Punishing: Gray Raven Plugin", name);
        Assert.Equal("A plugin for Punishing: Gray Raven in Collapse Launcher", description);
        Assert.Equal("eneshalat, Collapse Project Team", author);
        Assert.True(creationDatePtr != null);
        Assert.Equal(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), *creationDatePtr);
        Assert.Equal(PgrAssets.GetPluginAppIconBase64(), iconUrl);
        Assert.Equal(PgrAssets.GetNotificationPosterBase64(), posterUrl);
        Assert.False(iconUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        Assert.False(posterUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(2, presetCount);

        plugin.GetPresetConfig(0, out IPluginPresetConfig globalPreset);
        plugin.GetPresetConfig(1, out IPluginPresetConfig cnPreset);

        try
        {
            globalPreset.comGet_ProfileName(out string globalProfile);
            globalPreset.comGet_GameExecutableName(out string globalExe);
            globalPreset.comGet_LauncherGameDirectoryName(out string globalDirName);
            globalPreset.comGet_GameMainLanguage(out string globalLang);
            globalPreset.comGet_ZoneLogoUrl(out string globalLogoUrl);
            globalPreset.comGet_ZonePosterUrl(out string globalPosterUrl);
            globalPreset.comGet_ReleaseChannel(out GameReleaseChannel globalReleaseChannel);

            cnPreset.comGet_ProfileName(out string cnProfile);
            cnPreset.comGet_GameExecutableName(out string cnExe);
            cnPreset.comGet_GameMainLanguage(out string cnLang);
            cnPreset.comGet_ReleaseChannel(out GameReleaseChannel cnReleaseChannel);

            Assert.Equal("PgrGlobal", globalProfile);
            Assert.Equal("PGR.exe", globalExe);
            Assert.Equal("Punishing Gray Raven", globalDirName);
            Assert.Equal("en", globalLang);
            Assert.Equal(PgrAssets.OfficialAppIconUrl, globalLogoUrl);
            Assert.Equal(PgrAssets.OfficialPosterUrl, globalPosterUrl);
            Assert.Equal(GameReleaseChannel.OpenBeta, globalReleaseChannel);
            Assert.Equal(GameReleaseChannel.OpenBeta, cnReleaseChannel);

            Assert.Equal("PgrCn", cnProfile);
            Assert.Equal("PGR.exe", cnExe);
            Assert.Equal("zh-Hans", cnLang);

            Assert.Throws<ArgumentOutOfRangeException>(() => plugin.GetPresetConfig(2, out _));
            Assert.NotNull(selfUpdater);
        }
        finally
        {
            selfUpdater?.Free();
            globalPreset?.Free();
            cnPreset?.Free();
        }
    }

    [Fact]
    public async Task PgrPluginSelfUpdate_IncludesFiveCollapseMirrors_AndPrependsSettingsOverride()
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var defaultUpdater = new TestableSelfUpdate(store);

        string[] defaultUrls = defaultUpdater.GetConfiguredCdnUrls();
        Assert.Single(defaultUrls);
        Assert.Equal("https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest/download/", defaultUrls[0]);

        store.SavePresetSettings(
            PgrRegionDefinition.Global.ProfileName,
            new PgrPresetUserSettings
            {
                SelfUpdateCdnOverride = "https://127.0.0.1:9999/custom-pgr-update"
            });

        using var overrideUpdater = new TestableSelfUpdate(store);
        string[] overriddenUrls = overrideUpdater.GetConfiguredCdnUrls();

        Assert.Equal(2, overriddenUrls.Length);
        Assert.Equal("https://127.0.0.1:9999/custom-pgr-update/", overriddenUrls[0]);
        Assert.Equal("https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest/download/", overriddenUrls[1]);

        using HttpClient callerHttp = CreateNoAutoDecompressHttpClient();
        using (var nonOwningUpdater = new PgrPluginSelfUpdate(store, callerHttp))
        {
            nonOwningUpdater.Free();
        }

        // Caller-supplied HttpClient must NOT have been disposed by PgrPluginSelfUpdate.
        using var probeReq = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerHttp.SendAsync(probeReq, cts.Token));
    }

    [Fact]
    public async Task PgrPresetConfigBase_Dispose_FreesGameInstallerAndAllComponents()
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        using HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        var preset = new PgrGlobalPresetConfig(store, httpClient);

        Assert.Equal(0, await preset.InitializeAsync(CancellationToken.None));

        var installer = Assert.IsType<PgrGameInstaller>(preset.GameInstaller);
        var gm = Assert.IsType<PgrGameManager>(preset.GameManager);
        var media = Assert.IsType<PgrLauncherApiMedia>(preset.LauncherApiMedia);
        var news = Assert.IsType<PgrLauncherApiNews>(preset.LauncherApiNews);

        gm.SetGamePath(_gameDir);
        preset.Dispose();

        Assert.True(installer.IsInstanceDisposed);
        Assert.True(gm.IsInstanceDisposed);
        Assert.True(media.IsInstanceDisposed);
        Assert.True(news.IsInstanceDisposed);

        // Subsequent getters revive the same instances so cached GameManager and GameInstaller stay paired
        // and SetGamePath survives Collapse preset Free() + reload cycles.
        var revivedInstaller = Assert.IsType<PgrGameInstaller>(preset.GameInstaller);
        var revivedGm = Assert.IsType<PgrGameManager>(preset.GameManager);
        Assert.Same(installer, revivedInstaller);
        Assert.Same(gm, revivedGm);
        Assert.Same(revivedGm, revivedInstaller.GameManagerInstance);
        Assert.False(revivedInstaller.IsInstanceDisposed);
        Assert.False(revivedGm.IsInstanceDisposed);

        revivedGm.GetGamePath(out string? persistedPath);
        Assert.Equal(_gameDir, persistedPath);
        preset.Dispose();
    }

    [Fact]
    public void PgrGameSettings_CreatePage_ExposesDisplayLaunchAndApiKeys_AndValidatesDiscoveryUrlOverride()
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        using HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        using var preset = new PgrGlobalPresetConfig(store, httpClient);
        var settings = new PgrGameSettings(preset);

        GameSettingsPage page = settings.CreatePage();
        Assert.Equal(3, page.Sections.Count);
        Assert.Equal("Display & Window", page.Sections[0].Title);
        Assert.Equal("Launch", page.Sections[1].Title);
        Assert.Equal("Kuro API Override", page.Sections[2].Title);

        List<GameSettingEntry> allEntries = page.Sections.SelectMany(s => s.Entries).ToList();
        Assert.Equal(11, allEntries.Count);
        Assert.Contains(allEntries, e => e.Key == "display.mode" && e.Kind == GameSettingKind.Choice);
        Assert.Contains(allEntries, e => e.Key == "display.resolution_preset" && e.Kind == GameSettingKind.Choice);
        Assert.Contains(allEntries, e => e.Key == "display.custom_width" && e.Kind == GameSettingKind.Number);
        Assert.Contains(allEntries, e => e.Key == "display.custom_height" && e.Kind == GameSettingKind.Number);
        Assert.Contains(allEntries, e => e.Key == "display.vsync" && e.Kind == GameSettingKind.Choice);
        Assert.Contains(allEntries, e => e.Key == "display.fps_limit" && e.Kind == GameSettingKind.Choice);
        Assert.Contains(allEntries, e => e.Key == "display.monitor" && e.Kind == GameSettingKind.Choice);
        Assert.Contains(allEntries, e => e.Key == "launch.custom_arguments" && e.Kind == GameSettingKind.Text);
        Assert.Contains(allEntries, e => e.Key == "api.token_override" && e.Kind == GameSettingKind.Text);
        Assert.Contains(allEntries, e => e.Key == "api.app_id_override" && e.Kind == GameSettingKind.Text);
        Assert.Contains(allEntries, e => e.Key == "api.discovery_url_override" && e.Kind == GameSettingKind.Text);

        string json = GameSettingsPageSerializer.Serialize(page);
        GameSettingsPage? roundTripped = GameSettingsPageSerializer.Deserialize(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(3, roundTripped.Sections.Count);

        Assert.Throws<ArgumentException>(() => settings.SetValue("api.discovery_url_override", "not-a-valid-url"));
        Assert.Throws<ArgumentException>(() => settings.SetValue("api.discovery_url_override", "ftp://invalid.example.com"));
        Assert.Throws<ArgumentException>(() => settings.SetValue("api.discovery_url_override", "/relative/path"));
        Assert.Throws<ArgumentException>(() => settings.SetValue("unknown.key", "value"));

        settings.SetValue("api.discovery_url_override", "https://custom-discovery.example.com");
        settings.SetValue("api.discovery_url_override", string.Empty);
    }

    [Fact]
    public async Task ExportsGameSettings_Apply_Turns403StaleTokenInto200Ok_AndPreservesSelfUpdateOverride()
    {
        await using var server = new MockKuroServer();
        string baseUrl = server.BaseUri.ToString().TrimEnd('/');

        server.MapStatus(
            "/launcher/game/G143/50015_StaleToken/index.json",
            403,
            "<Error><Code>AccessDenied</Code></Error>",
            "application/xml");

        const string freshIndexJson = """
            {
              "default": {
                "cdnList": [
                  { "url": "https://cdn.example.com/", "P": 5000, "K1": 1, "K2": 1 }
                ],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.0/resources/",
                "config": {
                  "version": "4.9.0",
                  "indexFile": "launcher/game/G143/4.9.0/indexFile.json",
                  "indexFileMd5": "abcdef",
                  "baseUrl": "launcher/game/G143/4.9.0/",
                  "size": 100,
                  "unCompressSize": 200
                }
              }
            }
            """;

        server.MapJson("/launcher/game/G143/50015_FreshToken/index.json", freshIndexJson);

        var store = new PgrPluginSettingsStore(_settingsDir);
        store.SavePresetSettings(
            PgrRegionDefinition.Global.ProfileName,
            new PgrPresetUserSettings
            {
                TokenOverride = "StaleToken",
                DiscoveryUrlOverride = baseUrl,
                SelfUpdateCdnOverride = "https://mirror.example.com/pgr/"
            });

        using HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        using var preset = new PgrGlobalPresetConfig(store, httpClient);
        var exports = new TestExports();

        await Assert.ThrowsAsync<KuroTokenInvalidException>(() =>
            preset.PgrGameManager.InitializeAsync(CancellationToken.None));

        GameSettingsPage page = exports.CallGetGameSettingsPageCore(preset);
        Assert.Equal("StaleToken", page.Sections[2].Entries.Single(e => e.Key == "api.token_override").Value);

        exports.CallSetGameSettingValueCore(preset, "launch.custom_arguments", "-popupwindow");
        exports.CallSetGameSettingValueCore(preset, "api.token_override", "FreshToken");
        exports.CallApplyGameSettingsCore(preset);

        int initResult = await preset.PgrGameManager.InitializeAsync(CancellationToken.None);
        Assert.Equal(0, initResult);

        preset.PgrGameManager.GetApiGameVersion(out GameVersion apiVersion);
        Assert.Equal(new GameVersion(4, 9, 0, 0), apiVersion);

        PgrPresetUserSettings persistedGlobal = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
        Assert.Equal("FreshToken", persistedGlobal.TokenOverride);
        Assert.Equal("-popupwindow", persistedGlobal.CustomLaunchArguments);
        Assert.Equal(baseUrl, persistedGlobal.DiscoveryUrlOverride);
        Assert.Equal("https://mirror.example.com/pgr/", persistedGlobal.SelfUpdateCdnOverride);

        PgrPresetUserSettings persistedCn = store.GetPresetSettings(PgrRegionDefinition.CnOfficial.ProfileName);
        Assert.Null(persistedCn.TokenOverride);
    }

    [Theory]
    [InlineData("ACE-Service64", true)]
    [InlineData("ACE-Service64.exe", true)]
    [InlineData("ace-setup64", true)]
    [InlineData("SGuard64", true)]
    [InlineData("SGuardSvc64", true)]
    [InlineData("AntiCheatExpert", true)]
    [InlineData("AntiCheatExpertService.exe", true)]
    [InlineData("PGR", false)]
    [InlineData("PGR.exe", false)]
    [InlineData("PGRLauncher", false)]
    public void PgrProcessTracker_IsAceHelperProcessName_FiltersAceHelpers(string processName, bool expected)
    {
        Assert.Equal(expected, PgrProcessTracker.IsAceHelperProcessName(processName));
    }

    [Fact]
    public void PgrProcessTracker_MatchesGameExecutable_EnforcesExactDirAndElevatedFallback()
    {
        string expectedExe = Path.Combine(_gameDir, "PGR.exe");
        string otherDirExe = Path.Combine(_tempDir, "other", "PGR.exe");
        string aceInSameDir = Path.Combine(_gameDir, "ACE-Service64.exe");

        Assert.True(PgrProcessTracker.MatchesGameExecutable("PGR", expectedExe, expectedExe));
        Assert.True(PgrProcessTracker.MatchesGameExecutable("pgr", expectedExe.ToLowerInvariant(), expectedExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("PGR", otherDirExe, expectedExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("ACE-Service64", aceInSameDir, expectedExe));

        Assert.True(PgrProcessTracker.MatchesGameExecutable("PGR", null, expectedExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("ACE-Service64", null, expectedExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("SGuard64", null, expectedExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("PGRHelper", null, expectedExe));
    }

    [Fact]
    public void PgrProcessTracker_MatchesGameExecutable_HonorsCustomExecutableNameAndRejectsAceHelpers()
    {
        string customExe = Path.Combine(_gameDir, "PGR_Custom.exe");

        Assert.True(PgrProcessTracker.MatchesGameExecutable("PGR_Custom", null, customExe));
        Assert.True(PgrProcessTracker.MatchesGameExecutable("pgr_custom.exe", customExe, customExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("PGR", null, customExe));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("ACE-Service64", null, Path.Combine(_gameDir, "ACE-Service64.exe")));
        Assert.False(PgrProcessTracker.MatchesGameExecutable("SGuard64", null, customExe));
    }

    [Fact]
    public void PgrProcessTracker_MergeLaunchArguments_CombinesWithoutInjectingKrqlv()
    {
        Assert.Equal(string.Empty, PgrProcessTracker.MergeLaunchArguments(null, "   "));
        Assert.Equal("-screen-fullscreen 0", PgrProcessTracker.MergeLaunchArguments(" -screen-fullscreen 0 ", null));
        Assert.Equal("-popupwindow", PgrProcessTracker.MergeLaunchArguments(null, " -popupwindow "));
        Assert.Equal(
            "-screen-fullscreen 0 -popupwindow -window-mode exclusive",
            PgrProcessTracker.MergeLaunchArguments("-screen-fullscreen 0", "-popupwindow -window-mode exclusive"));
        Assert.DoesNotContain("-krqlv", PgrProcessTracker.MergeLaunchArguments("-a", "-b"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Exports_DiscordPresence_ReturnsFalseAndZeroPresenceId()
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        using HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        using var preset = new PgrGlobalPresetConfig(store, httpClient);
        var context = new DiscordPresenceExtension.DiscordPresenceContext(nint.Zero, preset);
        var exports = new TestExports();

        bool supported = exports.CallGetCurrentDiscordPresenceInfoCore(
            context,
            out ulong presenceId,
            out string? largeIconUrl,
            out string? largeIconTooltip,
            out string? smallIconUrl,
            out string? smallIconTooltip);

        Assert.False(supported);
        Assert.Equal(0UL, presenceId);
        Assert.Null(largeIconUrl);
        Assert.Null(largeIconTooltip);
        Assert.Null(smallIconUrl);
        Assert.Null(smallIconTooltip);
    }

    [Fact]
    public void Exports_GameRunningAndKill_WhenNotRunning_ReturnsSupportedAndFalse()
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        using HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        using var preset = new PgrGlobalPresetConfig(store, httpClient);
        preset.PgrGameManager.SetGamePath(_gameDir);

        var context = new GameManagerExtension.RunGameFromGameManagerContext
        {
            PresetConfig = preset,
            GameManager = preset.PgrGameManager,
            Plugin = null!,
            PluginHandle = nint.Zero,
            PrintGameLogCallback = null!
        };

        var exports = new TestExports();

        bool runningSupported = exports.CallIsGameRunningCore(context, out bool isRunning, out DateTime startTime);
        Assert.True(runningSupported);
        Assert.False(isRunning);
        Assert.Equal(default, startTime);

        bool killSupported = exports.CallKillRunningGameCore(context, out bool wasRunning, out DateTime killStartTime);
        Assert.True(killSupported);
        Assert.False(wasRunning);
        Assert.Equal(default, killStartTime);
    }

    [Fact]
    public void Exports_GetLaunchState_NormalizesTrailingDirectorySeparators()
    {
        Exports.LaunchTrackerState withoutSlash = Exports.GetLaunchState(@"C:\Games\PGR");
        Exports.LaunchTrackerState withBackslash = Exports.GetLaunchState(@"C:\Games\PGR\");
        Exports.LaunchTrackerState withForwardSlash = Exports.GetLaunchState(@"C:\Games\PGR/");
        Exports.LaunchTrackerState withWhitespace = Exports.GetLaunchState(@"  C:\Games\PGR\  ");

        Assert.Same(withoutSlash, withBackslash);
        Assert.Same(withoutSlash, withForwardSlash);
        Assert.Same(withoutSlash, withWhitespace);
    }

    [Fact]
    public unsafe void Exports_TryGetApiExport_ResolvesCoreV1AndExtensionExports()
    {
        // Trigger static constructor of Exports which registers TryGetApiExport callbacks via SharedStaticV1Ext.Load<PgrPlugin>.
        _ = new TestExports();
        delegate* unmanaged[Cdecl]<char*, void**, int> tryGetExport = &Exports.TryGetApiExport;

        ReadOnlySpan<string> expectedExports =
        [
            "GetPluginStandardVersion",
            "GetPluginVersion",
            "GetPlugin",
            "LaunchGameFromGameManagerAsync",
            "IsGameRunning",
            "WaitRunningGameAsync",
            "KillRunningGame",
            "GetCurrentDiscordPresenceInfo",
            "StartResizableWindowHookAsync",
            "RegisterSpeedThrottlerService",
            "SetPerFileProgressCallback",
            "GetGameSettingsPage",
            "SetGameSettingValue",
            "ApplyGameSettings",
            "GetCurrentPluginPath",
            "GetCurrentPluginDirectory",
            "GetCurrentLoaderPath",
            "GetCurrentLoaderDirectory"
        ];

        foreach (string exportName in expectedExports)
        {
            fixed (char* namePtr = exportName)
            {
                void* delegatePtr = null;
                int hr = tryGetExport(namePtr, &delegatePtr);
                Assert.Equal(0, hr);
                Assert.True(delegatePtr != null, $"Expected non-null export pointer for '{exportName}'.");
            }
        }

        fixed (char* versionNamePtr = "GetPluginVersion")
        {
            void* versionDelegate = null;
            Assert.Equal(0, tryGetExport(versionNamePtr, &versionDelegate));
            Assert.True(versionDelegate != null);
            // Hi3Helper.Plugin.Core 0.1.7 SharedStatic..cctor leaves GetUnknownPointerDelegate unrooted under JIT GC;
            // unmanaged invocation of GetPluginVersion is verified against the NativeAOT DLL in NativeAotExportVerificationTests.
            Assert.Equal(new Version(0, 2, 0, 0), typeof(PgrPlugin).Assembly.GetName().Version);
            Assert.Equal(new GameVersion(0, 1, 7, 0), SharedStatic.LibraryStandardVersion);
        }
    }

    [Fact]
    public async Task PresetConfig_AfterFreeAndReload_RecreatesMediaNewsManagerAndInstallerCleanly()
    {
        await using var server = new MockKuroServer();
        server.MapJson(
            "/launcher/game/G143/50015_TestToken123/index.json",
            """
            {
              "default": {
                "cdnList": [{ "url": "https://cdn.example.com/", "P": 1000, "K1": 1, "K2": 1 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "config": { "version": "4.9.0", "size": 1024 }
              }
            }
            """);
        server.MapJson(
            "/launcher/launcher/50015_TestToken123/G143/index.json",
            """{ "functionCode": { "background": "bg1", "backgroundSwitch": 1 } }""");
        server.MapJson(
            "/launcher/50015_TestToken123/G143/background/bg1/en.json",
            """{ "functionSwitch": 1, "backgroundFile": "https://cdn.example.com/bg.mp4", "backgroundFileType": 2, "slogan": "https://cdn.example.com/logo.png" }""");
        server.MapJson(
            "/launcher/50015_TestToken123/G143/information/en.json",
            """
            {
              "guidance": {
                "activity": { "desc": "Events", "contents": [{ "content": "Event 1", "jumpUrl": "https://example.com/e1", "time": "2026-12-01" }] },
                "notice": { "desc": "Notice", "contents": [] },
                "news": { "desc": "News", "contents": [] }
              },
              "slideshow": []
            }
            """);

        var store = new PgrPluginSettingsStore(_settingsDir);
        store.SavePresetSettings(
            PgrRegionDefinition.Global.ProfileName,
            new PgrPresetUserSettings
            {
                TokenOverride = "TestToken123",
                AppIdOverride = "50015",
                DiscoveryUrlOverride = server.BaseUri.ToString()
            });

        using HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        using var preset = new PgrGlobalPresetConfig(store, httpClient);

        // Simulate Collapse unloading/disposing the preset while NativeAOT keeps the singleton alive.
        preset.Free();

        preset.comGet_LauncherApiMedia(out ILauncherApiMedia? media1);
        preset.comGet_LauncherApiNews(out ILauncherApiNews? news1);
        preset.comGet_GameManager(out IGameManager? gm1);
        preset.comGet_GameInstaller(out IGameInstaller? installer1);

        Assert.NotNull(media1);
        Assert.NotNull(news1);
        Assert.NotNull(gm1);
        Assert.NotNull(installer1);

        var typedMedia1 = Assert.IsType<PgrLauncherApiMedia>(media1);
        var typedNews1 = Assert.IsType<PgrLauncherApiNews>(news1);
        var typedGm1 = Assert.IsType<PgrGameManager>(gm1);
        Assert.False(typedMedia1.IsInstanceDisposed);
        Assert.False(typedNews1.IsInstanceDisposed);
        Assert.False(typedGm1.IsInstanceDisposed);

        await typedMedia1.InitializeAsync(CancellationToken.None);
        await typedNews1.InitializeAsync(CancellationToken.None);
        await typedGm1.InitializeAsync(CancellationToken.None);

        typedGm1.GetApiGameVersion(out GameVersion apiVersion);
        Assert.Equal(new GameVersion(4, 9, 0), apiVersion);

        typedMedia1.GetBackgroundEntries(out nint bgHandle, out int bgCount, out bool bgDisposable, out bool bgAllocated);
        Assert.NotEqual(nint.Zero, bgHandle);
        Assert.Equal(1, bgCount);
        Assert.True(bgDisposable);
        Assert.True(bgAllocated);
        var bgMarshal = new PluginDisposableMemoryMarshal(bgHandle, bgCount, bgDisposable);
        PluginDisposableMemory<LauncherPathEntry> bgMem = bgMarshal.ToManagedSpan<LauncherPathEntry>();
        PgrLauncherApiMedia.FreeDisposableMemory(ref bgMem);

        // Simulate PluginLauncherApiWrapper.Dispose() freeing media directly while preset stays active.
        media1.Free();
        Assert.True(typedMedia1.IsInstanceDisposed);

        preset.comGet_LauncherApiMedia(out ILauncherApiMedia? media2);
        var typedMedia2 = Assert.IsType<PgrLauncherApiMedia>(media2);
        Assert.Same(media1, media2);
        Assert.False(typedMedia2.IsInstanceDisposed);
        await typedMedia2.InitializeAsync(CancellationToken.None);

        // Subsequent Free() remains clean and idempotent across reload cycles.
        preset.Free();
        preset.Free();
    }

    [Fact]
    public void PresetConfig_SharesSingleApiHttpClientAcrossManagerMediaAndNews()
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var preset = new PgrGlobalPresetConfig(store);

        var gm = Assert.IsType<PgrGameManager>(preset.GameManager);
        var media = Assert.IsType<PgrLauncherApiMedia>(preset.LauncherApiMedia);
        var news = Assert.IsType<PgrLauncherApiNews>(preset.LauncherApiNews);

        Assert.NotNull(gm.CurrentHttpClient);
        Assert.Same(gm.CurrentHttpClient, media.CurrentHttpClient);
        Assert.Same(gm.CurrentHttpClient, news.CurrentHttpClient);

        preset.Free();
        Assert.True(gm.IsInstanceDisposed);
        Assert.True(media.IsInstanceDisposed);
        Assert.True(news.IsInstanceDisposed);
    }

    [Fact]
    public void PgrPlugin_AfterDispose_RecreatesSelfUpdaterAndPresetsCleanly()
    {
        using var plugin = new PgrPlugin();
        plugin.Free();

        plugin.GetPluginSelfUpdater(out IPluginSelfUpdate updater1);
        Assert.NotNull(updater1);
        var typed1 = Assert.IsType<PgrPluginSelfUpdate>(updater1);
        Assert.False(typed1.IsInstanceDisposed);

        updater1.Free();
        Assert.True(typed1.IsInstanceDisposed);

        plugin.GetPluginSelfUpdater(out IPluginSelfUpdate updater2);
        Assert.NotNull(updater2);
        Assert.NotSame(updater1, updater2);
        Assert.False(Assert.IsType<PgrPluginSelfUpdate>(updater2).IsInstanceDisposed);

        plugin.GetPresetConfig(0, out IPluginPresetConfig preset);
        Assert.NotNull(preset);
        preset.comGet_LauncherApiMedia(out ILauncherApiMedia? media);
        Assert.NotNull(media);

        plugin.Free();
        plugin.Free();
    }

    [Fact]
    public async Task CachedComInstances_AcrossCollapseWrapperDisposeAndPresetFree_ReviveAndReinitCleanly()
    {
        await using var server = new MockKuroServer();
        server.MapJson(
            "/launcher/game/G143/50015_TestToken123/index.json",
            """
            {
              "default": {
                "cdnList": [{ "url": "https://cdn.example.com/", "P": 1000, "K1": 1, "K2": 1 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "config": { "version": "4.9.0", "size": 2048 }
              }
            }
            """);
        server.MapJson(
            "/launcher/launcher/50015_TestToken123/G143/index.json",
            """{ "functionCode": { "background": "bg1", "backgroundSwitch": 1 } }""");
        server.MapJson(
            "/launcher/50015_TestToken123/G143/background/bg1/en.json",
            """{ "functionSwitch": 1, "backgroundFile": "https://cdn.example.com/bg.mp4", "backgroundFileType": 2, "slogan": "https://cdn.example.com/logo.png" }""");
        server.MapJson(
            "/launcher/50015_TestToken123/G143/information/en.json",
            """
            {
              "guidance": {
                "activity": { "desc": "Events", "contents": [{ "content": "Event 1", "jumpUrl": "https://example.com/e1", "time": "2026-12-01" }] },
                "notice": { "desc": "Notice", "contents": [] },
                "news": { "desc": "News", "contents": [] }
              },
              "slideshow": []
            }
            """);

        var store = new PgrPluginSettingsStore(_settingsDir);
        store.SavePresetSettings(
            PgrRegionDefinition.Global.ProfileName,
            new PgrPresetUserSettings
            {
                TokenOverride = "TestToken123",
                AppIdOverride = "50015",
                DiscoveryUrlOverride = server.BaseUri.ToString()
            });

        // Use default preset-owned shared HttpClient (no httpClientOverride), matching live Collapse behavior.
        using var preset = new PgrGlobalPresetConfig(store);

        // Simulate Collapse PluginPresetConfigWrapper caching each COM wrapper once in backing fields.
        preset.comGet_GameManager(out IGameManager? cachedGmObj);
        preset.comGet_LauncherApiMedia(out ILauncherApiMedia? cachedMediaObj);
        preset.comGet_LauncherApiNews(out ILauncherApiNews? cachedNewsObj);
        preset.comGet_GameInstaller(out IGameInstaller? cachedInstallerObj);

        var gm = Assert.IsType<PgrGameManager>(cachedGmObj);
        var media = Assert.IsType<PgrLauncherApiMedia>(cachedMediaObj);
        var news = Assert.IsType<PgrLauncherApiNews>(cachedNewsObj);
        var installer = Assert.IsType<PgrGameInstaller>(cachedInstallerObj);

        // Initial load
        Assert.Equal(0, await gm.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await media.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await installer.InitializeAsync(CancellationToken.None));

        // Simulate PluginLauncherApiWrapper.Dispose() freeing media + news on region switch.
        media.Free();
        news.Free();

        Assert.Equal(0, await gm.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await media.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));

        // Simulate PluginPresetConfigWrapper.Dispose() calling preset.Free() (frees all children and disposes _sharedApiHttpClient),
        // then Collapse re-using the SAME cached COM references on next region load.
        preset.Free();

        Assert.True(gm.IsInstanceDisposed);
        Assert.True(media.IsInstanceDisposed);
        Assert.True(news.IsInstanceDisposed);
        Assert.True(installer.IsInstanceDisposed);

        Assert.Equal(0, await gm.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await media.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await installer.InitializeAsync(CancellationToken.None));

        gm.GetApiGameVersion(out GameVersion apiVersion);
        Assert.Equal(new GameVersion(4, 9, 0), apiVersion);

        long installSize = await installer.GetGameSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
        Assert.Equal(2048L, installSize);

        media.GetBackgroundEntries(out nint bgHandle, out int bgCount, out bool bgDisposable, out bool bgAllocated);
        Assert.True(bgAllocated);
        Assert.True(bgDisposable);
        Assert.NotEqual(nint.Zero, bgHandle);
        Assert.Equal(1, bgCount);
        var bgMarshal = new PluginDisposableMemoryMarshal(bgHandle, bgCount, bgDisposable);
        PluginDisposableMemory<LauncherPathEntry> bgMem = bgMarshal.ToManagedSpan<LauncherPathEntry>();
        PgrLauncherApiMedia.FreeDisposableMemory(ref bgMem);

        news.GetNewsEntries(out nint newsHandle, out int newsCount, out bool newsDisposable, out bool newsAllocated);
        Assert.True(newsAllocated);
        Assert.True(newsDisposable);
        Assert.NotEqual(nint.Zero, newsHandle);
        Assert.Equal(1, newsCount);
        var newsMarshal = new PluginDisposableMemoryMarshal(newsHandle, newsCount, newsDisposable);
        PluginDisposableMemory<LauncherNewsEntry> newsMem = newsMarshal.ToManagedSpan<LauncherNewsEntry>();
        PgrLauncherApiMedia.FreeDisposableMemory(ref newsMem);

        // Verify PgrPluginSelfUpdate also revives with a fresh non-disposed HttpClient after Free().
        using var selfUpdate = new TestableSelfUpdate(store);
        HttpClient firstClient = selfUpdate.GetUpdateHttpClientForTest();
        selfUpdate.Free();
        Assert.True(selfUpdate.IsInstanceDisposed);
        HttpClient revivedClient = selfUpdate.GetUpdateHttpClientForTest();
        Assert.False(selfUpdate.IsInstanceDisposed);
        Assert.NotSame(firstClient, revivedClient);
    }

    [Fact]
    public async Task DefaultHttpClients_RejectUntrustedSelfSignedTlsCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var certRequest = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        certRequest.CertificateExtensions.Add(sanBuilder.Build());

        using X509Certificate2 ephemeralCert = certRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        using X509Certificate2 serverCert = X509CertificateLoader.LoadPkcs12(
            ephemeralCert.Export(X509ContentType.Pkcs12),
            password: null);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task serverTask = Task.Run(async () =>
        {
            byte[] okResponse = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            for (int i = 0; i < 2; i++)
            {
                using TcpClient tcpClient = await listener.AcceptTcpClientAsync(cts.Token);
                using var sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    await sslStream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = serverCert,
                            ClientCertificateRequired = false
                        },
                        cts.Token);
                    await sslStream.WriteAsync(okResponse, cts.Token);
                    await sslStream.FlushAsync(cts.Token);
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException)
                {
                    // Expected when the client rejects the untrusted certificate during TLS handshake.
                }
            }
        }, cts.Token);

        var store = new PgrPluginSettingsStore(_settingsDir);
        using HttpClient gameClient = PgrGameManager.CreateDefaultHttpClient();
        using var selfUpdate = new TestableSelfUpdate(store);
        HttpClient updateClient = selfUpdate.GetUpdateHttpClientForTest();

        string url = $"https://127.0.0.1:{port}/";
        HttpRequestException gameEx = await Assert.ThrowsAsync<HttpRequestException>(() => gameClient.GetAsync(url, cts.Token));
        Assert.True(HasExceptionInChain<AuthenticationException>(gameEx), $"Expected AuthenticationException in chain, got: {gameEx}");

        HttpRequestException updateEx = await Assert.ThrowsAsync<HttpRequestException>(() => updateClient.GetAsync(url, cts.Token));
        Assert.True(HasExceptionInChain<AuthenticationException>(updateEx), $"Expected AuthenticationException in chain, got: {updateEx}");

        await serverTask;
    }

    private static bool HasExceptionInChain<TException>(Exception? ex) where TException : Exception
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is TException)
            {
                return true;
            }
        }

        return false;
    }
}
