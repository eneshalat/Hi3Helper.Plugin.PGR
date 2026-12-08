using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.PGR.Management;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Tests.Infrastructure;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class GameManagerAndMediaNewsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsDir;
    private readonly string _gameDir;

    public GameManagerAndMediaNewsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-gm-tests-{Guid.NewGuid():N}");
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

    private static PgrRegionDefinition CreateMockRegion(params string[] discoveryHosts) =>
        new(
            ProfileName: "PgrTest",
            GameId: "G143",
            DefaultAppId: "50015",
            DefaultToken: "TestToken123",
            DiscoveryHosts: discoveryHosts,
            Language: "en",
            ZoneName: "Test",
            ZoneFullName: "Punishing: Gray Raven (Test)",
            ZoneDescription: "Test zone",
            ZoneHomePageUrl: "https://pgr.kurogame.net/",
            LauncherGameDirectoryName: "Punishing Gray Raven",
            SupportedLanguages: ["en"],
            SocialLinks:
            [
                ("Official Website", "https://pgr.kurogame.net/"),
                ("Discord", "https://discord.com/invite/pgr")
            ]);

    private const string Index490With491ResourcesJson = """
        {
          "default": {
            "cdnList": [
              { "url": "https://cdn-low.example.com/", "P": 200, "K1": 1, "K2": 1 },
              { "url": "https://cdn-high.example.com", "P": 5000, "K1": 1, "K2": 1 }
            ],
            "version": "4.9.0",
            "resources": "launcher/game/G143/4.9.1/resource.json",
            "resourcesBasePath": "launcher/game/G143/4.9.1/resources/",
            "config": {
              "version": "4.9.0",
              "indexFile": "launcher/game/G143/4.9.1/indexFile.json",
              "indexFileMd5": "abcdef",
              "baseUrl": "launcher/game/G143/4.9.1/",
              "size": 1000,
              "unCompressSize": 2000,
              "patchType": "krpdiff",
              "patchConfig": [
                {
                  "version": "4.8.0",
                  "indexFile": "launcher/patch/4.8.0_4.9.0/indexFile.json",
                  "indexFileMd5": "11112222",
                  "baseUrl": "launcher/patch/4.8.0_4.9.0/",
                  "size": 500,
                  "unCompressSize": 900,
                  "patchType": "krpdiff"
                }
              ]
            }
          }
        }
        """;

    private const string IndexWithPredownloadJson = """
        {
          "default": {
            "cdnList": [
              { "url": "https://cdn-high.example.com/", "P": 5000, "K1": 1, "K2": 1 }
            ],
            "version": "4.9.0",
            "resources": "launcher/game/G143/4.9.1/resource.json",
            "resourcesBasePath": "launcher/game/G143/4.9.1/resources/",
            "config": {
              "version": "4.9.0",
              "patchConfig": [
                {
                  "version": "4.8.0",
                  "indexFile": "launcher/patch/4.8.0_4.9.0/indexFile.json",
                  "baseUrl": "launcher/patch/4.8.0_4.9.0/"
                }
              ]
            }
          },
          "predownload": {
            "cdnList": [
              { "url": "https://cdn-high.example.com/", "P": 5000, "K1": 1, "K2": 1 }
            ],
            "version": "4.10.0",
            "resources": "launcher/game/G143/4.10.0/resource.json",
            "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
            "config": {
              "version": "4.10.0",
              "patchConfig": [
                {
                  "version": "4.9.0",
                  "indexFile": "launcher/patch/4.9.0_4.10.0/indexFile.json",
                  "baseUrl": "launcher/patch/4.9.0_4.10.0/"
                }
              ]
            }
          }
        }
        """;

    private void CreateMinimalGameLayout(string? versionJsonContent = null)
    {
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), [0x4D, 0x5A]);
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        if (versionJsonContent is not null)
        {
            File.WriteAllText(Path.Combine(_gameDir, "version.json"), versionJsonContent, Encoding.UTF8);
        }
    }

    [Fact]
    public async Task PgrGameManager_InitializesAndHandles491Vs490Quirk()
    {
        await using var server = new MockKuroServer();
        const string indexPath = "/launcher/game/G143/50015_TestToken123/index.json";
        server.MapJson(indexPath, Index490With491ResourcesJson, gzip: true);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);

        int initResult = await gm.InitializeAsync(CancellationToken.None);
        Assert.Equal(0, initResult);

        gm.GetApiGameVersion(out GameVersion apiVersion);
        Assert.Equal(new GameVersion("4.9.0"), apiVersion);
        Assert.Equal("4.9.0", gm.CanonicalTargetVersionString);
        Assert.Equal(["https://cdn-high.example.com/", "https://cdn-low.example.com/"], gm.ActiveCdnRoots);

        // Not installed before PGR.exe + PGR_Data + version exist
        gm.SetGamePath(_gameDir);
        gm.LoadConfig();
        gm.IsGameInstalled(out bool installedEmpty);
        Assert.False(installedEmpty);

        // Missing PGR_Data -> still not installed even with PGR.exe and version.json
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), "{package_version:4.9.1}", Encoding.UTF8);
        gm.LoadConfig();
        gm.IsGameInstalled(out bool installedNoDataDir);
        Assert.False(installedNoDataDir);

        // Complete layout with local 4.9.1 vs API 4.9.0 -> installed, HasUpdate == false
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        gm.LoadConfig();
        gm.GetCurrentGameVersion(out GameVersion current491);
        Assert.Equal(new GameVersion("4.9.1"), current491);
        gm.IsGameInstalled(out bool installed491);
        gm.IsGameHasUpdate(out bool hasUpdate491);
        gm.IsGameHasPreload(out bool hasPreload491);
        Assert.True(installed491);
        Assert.False(hasUpdate491);
        Assert.False(hasPreload491);

        // Local 4.8.0 vs API 4.9.0 -> HasUpdate == true
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), "{package_version:4.8.0}", Encoding.UTF8);
        gm.LoadConfig();
        gm.IsGameHasUpdate(out bool hasUpdate480);
        Assert.True(hasUpdate480);
    }

    [Fact]
    public async Task PgrGameManager_PredownloadAndPatchLookup_WorkCorrectly()
    {
        await using var server = new MockKuroServer();
        const string indexPath = "/launcher/game/G143/50015_TestToken123/index.json";
        server.MapJson(indexPath, IndexWithPredownloadJson, gzip: false);

        CreateMinimalGameLayout("{package_version:4.9.1}");

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);

        await gm.InitializeAsync(CancellationToken.None);
        gm.SetGamePath(_gameDir);
        gm.LoadConfig();

        gm.GetApiPreloadGameVersion(out GameVersion preloadVersion);
        Assert.Equal(new GameVersion("4.10.0"), preloadVersion);
        Assert.Equal("4.10.0", gm.CanonicalPreloadVersionString);

        gm.IsGameHasPreload(out bool hasPreload);
        gm.IsGameHasUpdate(out bool hasUpdate);
        Assert.True(hasPreload);
        Assert.False(hasUpdate);

        // Exact patch lookup for 4.8.0 -> 4.9.0
        KuroGameConfigRef? exactPatch = gm.FindPatchConfigForVersion(new GameVersion("4.8.0"), preload: false);
        Assert.NotNull(exactPatch);
        Assert.Equal("launcher/patch/4.8.0_4.9.0/indexFile.json", exactPatch.IndexFile);

        // Major.Minor fallback: local 4.9.1 matches 4.9.0 patch base in predownload to 4.10.0
        KuroGameConfigRef? fallbackPatch = gm.FindPatchConfigForVersion(new GameVersion("4.9.1"), preload: true);
        Assert.NotNull(fallbackPatch);
        Assert.Equal("launcher/patch/4.9.0_4.10.0/indexFile.json", fallbackPatch.IndexFile);

        // Unmatched version returns null
        Assert.Null(gm.FindPatchConfigForVersion(new GameVersion("4.7.0"), preload: true));
    }

    [Fact]
    public async Task PgrGameManager_PredownloadNotNewerThanApi_IsIgnored()
    {
        await using var server = new MockKuroServer();
        const string indexPath = "/launcher/game/G143/50015_TestToken123/index.json";
        server.MapJson(indexPath, """
            {
              "default": {
                "cdnList": [{ "url": "https://cdn.example.com/", "P": 100 }],
                "version": "4.9.0"
              },
              "predownload": {
                "cdnList": [{ "url": "https://cdn.example.com/", "P": 100 }],
                "version": "4.9.0"
              }
            }
            """);

        CreateMinimalGameLayout("{package_version:4.8.0}");

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);

        await gm.InitializeAsync(CancellationToken.None);
        gm.SetGamePath(_gameDir);
        gm.LoadConfig();

        gm.GetApiPreloadGameVersion(out GameVersion preloadVersion);
        Assert.Equal(GameVersion.Empty, preloadVersion);
        gm.IsGameHasPreload(out bool hasPreload);
        Assert.False(hasPreload);
    }

    [Fact]
    public void PgrGameManager_SaveConfig_AtomicallyWritesLauncherDownloadConfig()
    {
        CreateMinimalGameLayout();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using HttpClient http = CreateNoAutoDecompressHttpClient();
        using var gm = new PgrGameManager(CreateMockRegion("https://example.invalid"), store, http);

        gm.SetGamePath(_gameDir);
        var version = new GameVersion("4.9.1");
        gm.SetCurrentGameVersion(in version);
        gm.SaveConfig();

        string configPath = Path.Combine(_gameDir, "launcherDownloadConfig.json");
        Assert.True(File.Exists(configPath));

        byte[] bytes = File.ReadAllBytes(configPath);
        KuroLauncherDownloadConfig? parsed = JsonSerializer.Deserialize(
            bytes,
            PgrJsonContext.Default.KuroLauncherDownloadConfig);

        Assert.NotNull(parsed);
        Assert.Equal("4.9.1", parsed.Version);
        Assert.Equal("4.9.1", parsed.ReUseVersion);
        Assert.Equal("50015", parsed.AppId);
        Assert.False(parsed.IsPreDownload);

        // Verify LoadConfig prefers launcherDownloadConfig.json
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), "{package_version:4.8.0}", Encoding.UTF8);
        gm.LoadConfig();
        gm.GetCurrentGameVersion(out GameVersion reloaded);
        Assert.Equal(new GameVersion("4.9.1"), reloaded);
    }

    [Fact]
    public async Task PgrGameManager_InvalidateCache_RefetchesWithUpdatedOverrides()
    {
        await using var server = new MockKuroServer();
        const string oldPath = "/launcher/game/G143/50015_TestToken123/index.json";
        const string newPath = "/launcher/game/G143/50015_RotatedToken/index.json";

        server.MapJson(oldPath, Index490With491ResourcesJson);
        server.MapJson(newPath, """
            {
              "default": {
                "cdnList": [{ "url": "https://cdn.example.com/", "P": 100 }],
                "config": { "version": "4.10.0" }
              }
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        PgrRegionDefinition region = CreateMockRegion(server.BaseUri.ToString());
        using var gm = new PgrGameManager(region, store, http);

        await gm.InitializeAsync(CancellationToken.None);
        // Cached second call should not hit network
        await gm.InitializeAsync(CancellationToken.None);
        Assert.Equal(1, server.GetRequestCount(oldPath));

        // Update token override and invalidate cache
        store.SavePresetSettings(region.ProfileName, new PgrPresetUserSettings { TokenOverride = "RotatedToken" });
        gm.InvalidateCache();

        await gm.InitializeAsync(CancellationToken.None);
        gm.GetApiGameVersion(out GameVersion updatedApiVersion);
        Assert.Equal(new GameVersion("4.10.0"), updatedApiVersion);
        Assert.Equal(1, server.GetRequestCount(newPath));
    }

    [Fact]
    public async Task PgrLauncherApiMedia_ParsesVideoAndSloganLogo_AndFreesCleanly()
    {
        await using var server = new MockKuroServer();
        server.MapJson("/launcher/launcher/50015_TestToken123/G143/index.json", """
            {
              "functionCode": {
                "background": "bg001",
                "backgroundSwitch": 1
              }
            }
            """);
        server.MapJson("/launcher/50015_TestToken123/G143/background/bg001/en.json", """
            {
              "functionSwitch": 1,
              "backgroundFile": "https://cdn.example.com/bg.mp4",
              "backgroundFileType": 2,
              "firstFrameImage": "https://cdn.example.com/first.png",
              "slogan": "https://cdn.example.com/slogan.png"
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var media = new PgrLauncherApiMedia(CreateMockRegion(server.BaseUri.ToString()), store, http);

        int initResult = await media.InitializeAsync(CancellationToken.None);
        Assert.Equal(0, initResult);

        media.GetBackgroundFlag(out LauncherBackgroundFlag bgFlag);
        media.GetLogoFlag(out LauncherBackgroundFlag logoFlag);
        Assert.Equal(LauncherBackgroundFlag.TypeIsVideo | LauncherBackgroundFlag.IsSourceFile, bgFlag);
        Assert.Equal(LauncherBackgroundFlag.TypeIsImage | LauncherBackgroundFlag.IsSourceFile, logoFlag);

        media.GetBackgroundEntries(out nint bgHandle, out int bgCount, out bool bgDisposable, out bool bgAllocated);
        Assert.True(bgAllocated);
        Assert.NotEqual(nint.Zero, bgHandle);
        Assert.Equal(1, bgCount);
        Assert.True(bgDisposable);

        var bgMarshal = new PluginDisposableMemoryMarshal(bgHandle, bgCount, bgDisposable);
        using PluginDisposableMemory<LauncherPathEntry> bgSpan = bgMarshal.ToManagedSpan<LauncherPathEntry>();
        using (LauncherPathEntry bgEntry = bgSpan[0])
        {
            Assert.Equal("https://cdn.example.com/bg.mp4", bgEntry.Path);
        }

        media.GetLogoOverlayEntries(out nint logoHandle, out int logoCount, out bool logoDisposable, out bool logoAllocated);
        Assert.True(logoAllocated);
        Assert.NotEqual(nint.Zero, logoHandle);
        Assert.Equal(1, logoCount);
        Assert.True(logoDisposable);

        var logoMarshal = new PluginDisposableMemoryMarshal(logoHandle, logoCount, logoDisposable);
        using PluginDisposableMemory<LauncherPathEntry> logoSpan = logoMarshal.ToManagedSpan<LauncherPathEntry>();
        using (LauncherPathEntry logoEntry = logoSpan[0])
        {
            Assert.Equal("https://cdn.example.com/slogan.png", logoEntry.Path);
        }

        // InvalidateCache and Free/Dispose should release allocations cleanly and return empty handles afterwards
        media.InvalidateCache();
        media.GetBackgroundEntries(out nint afterHandle, out int afterCount, out bool afterDisposable, out bool afterAllocated);
        Assert.Equal(nint.Zero, afterHandle);
        Assert.Equal(0, afterCount);
        Assert.False(afterDisposable);
        Assert.False(afterAllocated);

        media.Free();
        media.Dispose();
    }

    [Fact]
    public async Task PgrLauncherApiMedia_ImageFallbackAnd404_ReturnValidOrEmptyHandles()
    {
        await using var server = new MockKuroServer();
        server.MapJson("/launcher/launcher/50015_TestToken123/G143/index.json", """
            {
              "functionCode": {
                "background": "bg_img",
                "backgroundSwitch": 1
              }
            }
            """);
        server.MapJson("/launcher/50015_TestToken123/G143/background/bg_img/en.json", """
            {
              "functionSwitch": 1,
              "backgroundFile": "",
              "backgroundFileType": 1,
              "firstFrameImage": "https://cdn.example.com/fallback.png",
              "slogan": ""
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var media = new PgrLauncherApiMedia(CreateMockRegion(server.BaseUri.ToString()), store, http);

        await media.InitializeAsync(CancellationToken.None);
        media.GetBackgroundFlag(out LauncherBackgroundFlag bgFlag);
        media.GetLogoFlag(out LauncherBackgroundFlag logoFlag);
        Assert.Equal(LauncherBackgroundFlag.TypeIsImage | LauncherBackgroundFlag.IsSourceFile, bgFlag);
        Assert.Equal(LauncherBackgroundFlag.None, logoFlag);

        media.GetBackgroundEntries(out nint bgHandle, out int bgCount, out bool bgDisposable, out bool bgAllocated);
        Assert.True(bgAllocated);
        Assert.True(bgDisposable);
        var bgMarshal = new PluginDisposableMemoryMarshal(bgHandle, bgCount, bgDisposable);
        using PluginDisposableMemory<LauncherPathEntry> bgSpan = bgMarshal.ToManagedSpan<LauncherPathEntry>();
        using (LauncherPathEntry bgEntry = bgSpan[0])
        {
            Assert.Equal("https://cdn.example.com/fallback.png", bgEntry.Path);
        }

        media.GetLogoOverlayEntries(out nint logoHandle, out int logoCount, out bool logoDisposable, out bool logoAllocated);
        Assert.Equal(nint.Zero, logoHandle);
        Assert.Equal(0, logoCount);
        Assert.False(logoDisposable);
        Assert.False(logoAllocated);

        // Now test 404 fallback
        await using var server404 = new MockKuroServer();
        using var media404 = new PgrLauncherApiMedia(CreateMockRegion(server404.BaseUri.ToString()), store, http);
        int res404 = await media404.InitializeAsync(CancellationToken.None);
        Assert.Equal(0, res404);

        media404.GetBackgroundFlag(out LauncherBackgroundFlag flag404);
        media404.GetLogoFlag(out LauncherBackgroundFlag logoFlag404);
        Assert.Equal(LauncherBackgroundFlag.None, flag404);
        Assert.Equal(LauncherBackgroundFlag.None, logoFlag404);

        media404.GetBackgroundEntries(out nint h404, out int c404, out bool d404, out bool a404);
        Assert.Equal(nint.Zero, h404);
        Assert.Equal(0, c404);
        Assert.False(d404);
        Assert.False(a404);
    }

    [Fact]
    public async Task PgrLauncherApiNews_MapsNewsCarouselSocialAndHandles404Gracefully()
    {
        await using var server = new MockKuroServer();
        server.MapJson("/launcher/50015_TestToken123/G143/information/en.json", """
            {
              "guidance": {
                "activity": {
                  "desc": "Events",
                  "contents": [
                    { "content": "Event One", "jumpUrl": "https://example.com/ev1", "time": "2026-12-01" }
                  ]
                },
                "notice": {
                  "desc": "Notices",
                  "contents": [
                    { "content": "Maintenance Notice", "jumpUrl": "https://example.com/no1", "time": "2026-12-02" }
                  ]
                },
                "news": {
                  "desc": "News",
                  "contents": [
                    { "content": "Patch Notes", "jumpUrl": "https://example.com/nw1", "time": "2026-12-03" }
                  ]
                }
              },
              "slideshow": [
                { "url": "https://cdn.example.com/slide1.png", "jumpUrl": "https://example.com/s1", "carouselNotes": "Banner 1", "md5": "111" },
                { "url": "https://cdn.example.com/slide2.png", "jumpUrl": "https://example.com/s2", "carouselNotes": "Banner 2", "md5": "222" }
              ]
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var news = new PgrLauncherApiNews(CreateMockRegion(server.BaseUri.ToString()), store, http);

        int initRes = await news.InitializeAsync(CancellationToken.None);
        Assert.Equal(0, initRes);

        news.GetNewsEntries(out nint newsHandle, out int newsCount, out bool newsDisposable, out bool newsAllocated);
        Assert.True(newsAllocated);
        Assert.Equal(3, newsCount);
        Assert.True(newsDisposable);
        var newsMarshal = new PluginDisposableMemoryMarshal(newsHandle, newsCount, newsDisposable);
        using PluginDisposableMemory<LauncherNewsEntry> newsSpan = newsMarshal.ToManagedSpan<LauncherNewsEntry>();
        using (LauncherNewsEntry e0 = newsSpan[0])
        {
            Assert.Equal("Event One", e0.Title);
            Assert.Equal(LauncherNewsEntryType.Event, e0.Type);
        }

        using (LauncherNewsEntry e1 = newsSpan[1])
        {
            Assert.Equal("Maintenance Notice", e1.Title);
            Assert.Equal(LauncherNewsEntryType.Notice, e1.Type);
        }

        using (LauncherNewsEntry e2 = newsSpan[2])
        {
            Assert.Equal("Patch Notes", e2.Title);
            Assert.Equal(LauncherNewsEntryType.Info, e2.Type);
        }

        news.GetCarouselEntries(out nint carHandle, out int carCount, out bool carDisposable, out bool carAllocated);
        Assert.True(carAllocated);
        Assert.Equal(2, carCount);
        Assert.True(carDisposable);
        var carMarshal = new PluginDisposableMemoryMarshal(carHandle, carCount, carDisposable);
        using PluginDisposableMemory<LauncherCarouselEntry> carSpan = carMarshal.ToManagedSpan<LauncherCarouselEntry>();
        using (LauncherCarouselEntry c0 = carSpan[0])
        {
            Assert.Equal("Banner 1", c0.Description);
            Assert.Equal("https://cdn.example.com/slide1.png", c0.ImageUrl);
            Assert.Equal("https://example.com/s1", c0.ClickUrl);
        }

        carSpan[1].Dispose();

        news.GetSocialMediaEntries(out nint socHandle, out int socCount, out bool socDisposable, out bool socAllocated);
        Assert.True(socAllocated);
        Assert.Equal(2, socCount);
        Assert.True(socDisposable);
        var socMarshal = new PluginDisposableMemoryMarshal(socHandle, socCount, socDisposable);
        using PluginDisposableMemory<LauncherSocialMediaEntry> socSpan = socMarshal.ToManagedSpan<LauncherSocialMediaEntry>();
        using (LauncherSocialMediaEntry s0 = socSpan[0])
        {
            Assert.Equal("Official Website", s0.Description);
            Assert.Equal("https://pgr.kurogame.net/", s0.ClickUrl);
        }

        using (LauncherSocialMediaEntry s1 = socSpan[1])
        {
            Assert.Equal("Discord", s1.Description);
            Assert.Equal("https://discord.com/invite/pgr", s1.ClickUrl);
        }

        news.InvalidateCache();
        news.GetNewsEntries(out nint afterH, out int afterC, out bool afterD, out bool afterA);
        Assert.Equal(nint.Zero, afterH);
        Assert.Equal(0, afterC);
        Assert.False(afterD);
        Assert.False(afterA);

        // 404 case: empty news & carousel, curated social links remain available
        await using var server404 = new MockKuroServer();
        using var news404 = new PgrLauncherApiNews(CreateMockRegion(server404.BaseUri.ToString()), store, http);
        int res404 = await news404.InitializeAsync(CancellationToken.None);
        Assert.Equal(0, res404);

        news404.GetNewsEntries(out nint n404H, out int n404C, out bool n404D, out bool n404A);
        Assert.Equal(nint.Zero, n404H);
        Assert.Equal(0, n404C);
        Assert.False(n404D);
        Assert.False(n404A);

        news404.GetCarouselEntries(out nint c404H, out int c404C, out bool c404D, out bool c404A);
        Assert.Equal(nint.Zero, c404H);
        Assert.Equal(0, c404C);
        Assert.False(c404D);
        Assert.False(c404A);

        news404.GetSocialMediaEntries(out nint s404H, out int s404C, out bool s404D, out bool s404A);
        Assert.True(s404A);
        Assert.True(s404D);
        Assert.Equal(2, s404C);
        FreeExportedSpan<LauncherSocialMediaEntry>(s404H, s404C, s404D);
    }

    [Fact]
    public async Task PgrLauncherApiNews_LiveSocialEndpoint_PopulatesSideIconsAndQrCodes()
    {
        await using var server = new MockKuroServer();
        server.MapJson(
            "/launcher/G143/50015_TestToken123/social/en.json",
            """
            {
              "data": [
                {
                  "icon": "https://cdn.example.com/icons/discord.png",
                  "name": "Discord",
                  "iconJumpUrl": "https://discord.gg/pgr",
                  "qrCode": null
                },
                {
                  "icon": "https://cdn.example.com/icons/wechat.png",
                  "name": "WeChat",
                  "iconJumpUrl": null,
                  "qrCode": {
                    "qrCodeUrl": "https://cdn.example.com/qr/wechat.png",
                    "qrCodeExplain": "Scan QR"
                  }
                }
              ],
              "switch": 1
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var news = new PgrLauncherApiNews(CreateMockRegion(server.BaseUri.ToString()), store, http);

        Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));

        news.GetSocialMediaEntries(out nint socHandle, out int socCount, out bool socDisposable, out bool socAllocated);
        Assert.True(socAllocated);
        Assert.True(socDisposable);
        Assert.Equal(2, socCount);

        var socMarshal = new PluginDisposableMemoryMarshal(socHandle, socCount, socDisposable);
        using PluginDisposableMemory<LauncherSocialMediaEntry> socSpan = socMarshal.ToManagedSpan<LauncherSocialMediaEntry>();

        using (LauncherSocialMediaEntry s0 = socSpan[0])
        {
            Assert.Equal("https://cdn.example.com/icons/discord.png", s0.IconPath);
            Assert.Equal("Discord", s0.Description);
            Assert.Equal("https://discord.gg/pgr", s0.ClickUrl);
            Assert.True(s0.Flags.HasFlag(LauncherSocialMediaEntryFlag.IconIsPath));
        }

        using (LauncherSocialMediaEntry s1 = socSpan[1])
        {
            Assert.Equal("https://cdn.example.com/icons/wechat.png", s1.IconPath);
            Assert.Equal("WeChat", s1.Description);
            Assert.Null(s1.ClickUrl);
            Assert.Equal("https://cdn.example.com/qr/wechat.png", s1.QrPath);
            Assert.Equal("Scan QR", s1.QrDescription);
            Assert.True(s1.Flags.HasFlag(LauncherSocialMediaEntryFlag.QrImageIsPath));
        }
    }

    [Fact]
    public async Task DefaultHttpClients_UseNoAutoDecompressAndDisposeCleanly()
    {
        await using var server = new MockKuroServer();
        server.MapBytes(
            "/launcher/game/G143/50015_TestToken123/index.json",
            System.Text.Encoding.UTF8.GetBytes(Index490With491ResourcesJson),
            contentType: "application/octet-stream",
            supportsRange: false);
        server.MapBytes(
            "/assets/bg.bin",
            [1, 2, 3, 4, 5, 6],
            contentType: "application/octet-stream",
            supportsRange: false);

        var store = new PgrPluginSettingsStore(_settingsDir);
        PgrRegionDefinition region = CreateMockRegion(server.BaseUri.ToString());

        using (var gm = new PgrGameManager(region, store))
        {
            Assert.Equal(0, await gm.InitializeAsync(CancellationToken.None));
            CreateMinimalGameLayout("{package_version:4.9.1}");
            gm.SetGamePath(_gameDir);
            string? found = await gm.FindExistingInstallPathInternalAsync(CancellationToken.None);
            Assert.Equal(Path.GetFullPath(_gameDir), found);
        }

        using (var media = new PgrLauncherApiMedia(region, store))
        {
            using var ms = new MemoryStream();
            await media.DownloadAssetInternalAsync($"{server.BaseUri}assets/bg.bin", ms, CancellationToken.None);
            Assert.Equal([1, 2, 3, 4, 5, 6], ms.ToArray());
        }

        using (var news = new PgrLauncherApiNews(region, store))
        {
            Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));
            news.Free();
        }
    }

    [Fact]
    public async Task InitAsync_RevivesAfterSequentialFree_AndGuardsMidAwaitDispose()
    {
        await using var server = new MockKuroServer();
        server.MapJson(
            "/launcher/game/G143/50015_TestToken123/index.json",
            Index490With491ResourcesJson);
        server.MapJson(
            "/launcher/launcher/50015_TestToken123/G143/index.json",
            """{ "functionCode": { "background": "bg1" } }""");
        server.MapJson(
            "/launcher/50015_TestToken123/G143/background/bg1/en.json",
            """{ "backgroundFile": "https://cdn.example.com/bg.png", "backgroundFileType": 1, "slogan": "https://cdn.example.com/logo.png" }""");
        server.MapJson(
            "/launcher/50015_TestToken123/G143/information/en.json",
            """{ "slideshow": [{ "url": "https://cdn.example.com/s.png", "jumpUrl": "https://example.com", "carouselNotes": "B" }] }""");

        var store = new PgrPluginSettingsStore(_settingsDir);
        PgrRegionDefinition liveRegion = CreateMockRegion(server.BaseUri.ToString());

        // 1. Sequential Dispose()/Free() before InitAsync revives cleanly (including standalone self-owned HttpClients).
        using (var gmSelfOwned = new PgrGameManager(liveRegion, store))
        using (var mediaSelfOwned = new PgrLauncherApiMedia(liveRegion, store))
        using (var newsSelfOwned = new PgrLauncherApiNews(liveRegion, store))
        {
            gmSelfOwned.Free();
            mediaSelfOwned.Free();
            newsSelfOwned.Free();

            Assert.True(gmSelfOwned.IsInstanceDisposed);
            Assert.True(mediaSelfOwned.IsInstanceDisposed);
            Assert.True(newsSelfOwned.IsInstanceDisposed);

            Assert.Equal(0, await gmSelfOwned.InitializeAsync(CancellationToken.None));
            Assert.Equal(0, await mediaSelfOwned.InitializeAsync(CancellationToken.None));
            Assert.Equal(0, await newsSelfOwned.InitializeAsync(CancellationToken.None));

            Assert.False(gmSelfOwned.IsInstanceDisposed);
            Assert.False(mediaSelfOwned.IsInstanceDisposed);
            Assert.False(newsSelfOwned.IsInstanceDisposed);
            Assert.NotNull(gmSelfOwned.CachedIndex);

            mediaSelfOwned.GetBackgroundEntries(out nint bgH1, out int bgC1, out bool bgD1, out bool bgA1);
            Assert.True(bgA1);
            Assert.True(bgD1);
            Assert.NotEqual(nint.Zero, bgH1);
            Assert.Equal(1, bgC1);
            FreeExportedSpan<LauncherPathEntry>(bgH1, bgC1, bgD1);

            newsSelfOwned.GetCarouselEntries(out nint carH1, out int carC1, out bool carD1, out bool carA1);
            Assert.True(carA1);
            Assert.True(carD1);
            Assert.NotEqual(nint.Zero, carH1);
            Assert.Equal(1, carC1);
            FreeExportedSpan<LauncherCarouselEntry>(carH1, carC1, carD1);

            // Second Free() -> InitAsync() cycle
            gmSelfOwned.Free();
            mediaSelfOwned.Free();
            newsSelfOwned.Free();

            Assert.Equal(0, await gmSelfOwned.InitializeAsync(CancellationToken.None));
            Assert.Equal(0, await mediaSelfOwned.InitializeAsync(CancellationToken.None));
            Assert.Equal(0, await newsSelfOwned.InitializeAsync(CancellationToken.None));
        }

        // 2. Disposed mid-await during InitAsync: aborts with ObjectDisposedException and leaks no state,
        //    and a subsequent fresh InitAsync call on the same instance succeeds cleanly.
        PgrRegionDefinition region = CreateMockRegion("https://delayed.example.invalid");

        var gmGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gmReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gmHandler = new GateHttpMessageHandler(async (req, _) =>
        {
            gmReached.TrySetResult();
            await gmGate.Task.ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Index490With491ResourcesJson, Encoding.UTF8, "application/json")
            };
        });
        using var gmHttp = new HttpClient(gmHandler);
        using var gm = new PgrGameManager(region, store, gmHttp);
        Task<int> gmTask = gm.InitializeAsync(CancellationToken.None);
        await gmReached.Task;
        gm.Dispose();
        gmGate.SetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => gmTask);
        Assert.Null(gm.CachedIndex);
        Assert.Equal(0, await gm.InitializeAsync(CancellationToken.None));
        Assert.NotNull(gm.CachedIndex);

        var mediaGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediaReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var mediaHandler = new GateHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/index.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"functionCode":{"background":"bg1"}}""", Encoding.UTF8, "application/json")
                };
            }

            mediaReached.TrySetResult();
            await mediaGate.Task.ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"backgroundFile":"https://cdn.example.com/bg.png","backgroundFileType":1,"slogan":"https://cdn.example.com/logo.png"}""", Encoding.UTF8, "application/json")
            };
        });
        using var mediaHttp = new HttpClient(mediaHandler);
        using var media = new PgrLauncherApiMedia(region, store, mediaHttp);
        Task<int> mediaTask = media.InitializeAsync(CancellationToken.None);
        await mediaReached.Task;
        media.Dispose();
        mediaGate.SetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => mediaTask);
        media.GetBackgroundEntries(out nint bgHandle, out int bgCount, out _, out bool bgAllocated);
        Assert.False(bgAllocated);
        Assert.Equal(nint.Zero, bgHandle);
        Assert.Equal(0, bgCount);
        Assert.Equal(0, await media.InitializeAsync(CancellationToken.None));
        media.GetBackgroundEntries(out nint bgHandle2, out int bgCount2, out bool bgDisp2, out bool bgAllocated2);
        Assert.True(bgAllocated2);
        Assert.True(bgDisp2);
        Assert.NotEqual(nint.Zero, bgHandle2);
        Assert.Equal(1, bgCount2);
        FreeExportedSpan<LauncherPathEntry>(bgHandle2, bgCount2, bgDisp2);

        var newsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newsReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var newsHandler = new GateHttpMessageHandler(async (req, _) =>
        {
            newsReached.TrySetResult();
            await newsGate.Task.ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"slideshow":[{"url":"https://cdn.example.com/s.png","jumpUrl":"https://example.com","carouselNotes":"B"}]}""", Encoding.UTF8, "application/json")
            };
        });
        using var newsHttp = new HttpClient(newsHandler);
        using var news = new PgrLauncherApiNews(region, store, newsHttp);
        Task<int> newsTask = news.InitializeAsync(CancellationToken.None);
        await newsReached.Task;
        news.Dispose();
        newsGate.SetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => newsTask);
        news.GetCarouselEntries(out nint carHandle, out int carCount, out _, out bool carAllocated);
        news.GetSocialMediaEntries(out nint socHandle, out int socCount, out _, out bool socAllocated);
        Assert.False(carAllocated);
        Assert.Equal(nint.Zero, carHandle);
        Assert.Equal(0, carCount);
        Assert.False(socAllocated);
        Assert.Equal(nint.Zero, socHandle);
        Assert.Equal(0, socCount);
        Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));
        news.GetCarouselEntries(out nint carHandle2, out int carCount2, out bool carDisp2, out bool carAllocated2);
        news.GetSocialMediaEntries(out nint socHandle2, out int socCount2, out bool socDisp2, out bool socAllocated2);
        Assert.True(carAllocated2);
        Assert.True(carDisp2);
        Assert.NotEqual(nint.Zero, carHandle2);
        Assert.Equal(1, carCount2);
        Assert.True(socAllocated2);
        Assert.True(socDisp2);
        Assert.NotEqual(nint.Zero, socHandle2);
        Assert.Equal(2, socCount2);
        FreeExportedSpan<LauncherCarouselEntry>(carHandle2, carCount2, carDisp2);
        FreeExportedSpan<LauncherSocialMediaEntry>(socHandle2, socCount2, socDisp2);
    }

    [Fact]
    public async Task MediaAndNews_RepeatedHostStyleConsumption_DoesNotDoubleFree()
    {
        await using var server = new MockKuroServer();
        server.MapJson("/launcher/launcher/50015_TestToken123/G143/index.json", """
            {
              "functionCode": {
                "background": "bg001",
                "backgroundSwitch": 1
              }
            }
            """);
        server.MapJson("/launcher/50015_TestToken123/G143/background/bg001/en.json", """
            {
              "functionSwitch": 1,
              "backgroundFile": "https://cdn.example.com/bg.mp4",
              "backgroundFileType": 2,
              "slogan": "https://cdn.example.com/slogan.png"
            }
            """);
        server.MapJson("/launcher/50015_TestToken123/G143/information/en.json", """
            {
              "guidance": {
                "news": {
                  "desc": "News",
                  "contents": [
                    { "content": "Patch Notes", "jumpUrl": "https://example.com/nw1", "time": "2026-12-03" }
                  ]
                }
              },
              "slideshow": [
                { "url": "https://cdn.example.com/slide1.png", "jumpUrl": "https://example.com/s1", "carouselNotes": "Banner 1" }
              ]
            }
            """);
        server.MapJson("/launcher/G143/50015_TestToken123/social/en.json", """
            {
              "data": [
                {
                  "icon": "https://cdn.example.com/icons/discord.png",
                  "name": "Discord",
                  "iconJumpUrl": "https://discord.gg/pgr",
                  "qrCode": {
                    "qrCodeUrl": "https://cdn.example.com/qr/discord.png",
                    "qrCodeExplain": "Join Discord"
                  }
                }
              ]
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        PgrRegionDefinition region = CreateMockRegion(server.BaseUri.ToString());

        using var media = new PgrLauncherApiMedia(region, store, http);
        using var news = new PgrLauncherApiNews(region, store, http);
        Assert.Equal(0, await media.InitializeAsync(CancellationToken.None));
        Assert.Equal(0, await news.InitializeAsync(CancellationToken.None));

        // Simulate CollapseLauncher's PluginLauncherApiWrapper loop across multiple consecutive loads:
        // each iteration copies entry by value into a `using` local and calls ForceDispose() on the span.
        for (int iteration = 0; iteration < 3; iteration++)
        {
            media.GetBackgroundEntries(out nint bgH, out int bgC, out bool bgD, out bool bgA);
            Assert.True(bgA);
            Assert.True(bgD);
            Assert.Equal(1, bgC);
            Assert.NotEqual(nint.Zero, bgH);
            ConsumeAsCollapseHost<LauncherPathEntry>(bgH, bgC, bgD, e => Assert.Equal("https://cdn.example.com/bg.mp4", e.Path));

            media.GetLogoOverlayEntries(out nint logoH, out int logoC, out bool logoD, out bool logoA);
            Assert.True(logoA);
            Assert.True(logoD);
            Assert.Equal(1, logoC);
            Assert.NotEqual(nint.Zero, logoH);
            ConsumeAsCollapseHost<LauncherPathEntry>(logoH, logoC, logoD, e => Assert.Equal("https://cdn.example.com/slogan.png", e.Path));

            news.GetNewsEntries(out nint nH, out int nC, out bool nD, out bool nA);
            Assert.True(nA);
            Assert.True(nD);
            Assert.Equal(1, nC);
            Assert.NotEqual(nint.Zero, nH);
            ConsumeAsCollapseHost<LauncherNewsEntry>(nH, nC, nD, e => Assert.Equal("Patch Notes", e.Title));

            news.GetCarouselEntries(out nint cH, out int cC, out bool cD, out bool cA);
            Assert.True(cA);
            Assert.True(cD);
            Assert.Equal(1, cC);
            Assert.NotEqual(nint.Zero, cH);
            ConsumeAsCollapseHost<LauncherCarouselEntry>(cH, cC, cD, e => Assert.Equal("https://cdn.example.com/slide1.png", e.ImageUrl));

            news.GetSocialMediaEntries(out nint sH, out int sC, out bool sD, out bool sA);
            Assert.True(sA);
            Assert.True(sD);
            Assert.Equal(1, sC);
            Assert.NotEqual(nint.Zero, sH);
            ConsumeAsCollapseHost<LauncherSocialMediaEntry>(sH, sC, sD, e =>
            {
                Assert.Equal("Discord", e.Description);
                Assert.Equal("https://discord.gg/pgr", e.ClickUrl);
                Assert.Equal("https://cdn.example.com/qr/discord.png", e.QrPath);
                Assert.Equal("Join Discord", e.QrDescription);
            });
        }

        // Also cover fallback social links path across repeated host-style consumption + Free()/Dispose().
        await using var fallbackServer = new MockKuroServer();
        using var fallbackNews = new PgrLauncherApiNews(CreateMockRegion(fallbackServer.BaseUri.ToString()), store, http);
        Assert.Equal(0, await fallbackNews.InitializeAsync(CancellationToken.None));

        for (int iteration = 0; iteration < 3; iteration++)
        {
            fallbackNews.GetSocialMediaEntries(out nint fbH, out int fbC, out bool fbD, out bool fbA);
            Assert.True(fbA);
            Assert.True(fbD);
            Assert.Equal(2, fbC);
            ConsumeAsCollapseHost<LauncherSocialMediaEntry>(fbH, fbC, fbD, e => Assert.False(string.IsNullOrEmpty(e.ClickUrl)));
        }

        media.InvalidateCache();
        news.InvalidateCache();
        fallbackNews.Free();
    }

    private static void ConsumeAsCollapseHost<T>(nint handle, int count, bool isDisposable, Action<T>? inspect = null)
        where T : unmanaged, IDisposable
    {
        var marshal = new PluginDisposableMemoryMarshal(handle, count, isDisposable);
        using PluginDisposableMemory<T> memory = marshal.ToManagedSpan<T>();
        for (int i = 0; i < memory.Length; i++)
        {
            using T entry = memory[i];
            inspect?.Invoke(entry);
        }
    }

    private static void FreeExportedSpan<T>(nint handle, int count, bool isDisposable)
        where T : unmanaged, IDisposable =>
        ConsumeAsCollapseHost<T>(handle, count, isDisposable);

    private sealed class GateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
