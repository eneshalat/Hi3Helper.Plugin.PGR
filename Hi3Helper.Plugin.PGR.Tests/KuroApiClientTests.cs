using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Tests.Infrastructure;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class KuroApiClientTests : IDisposable
{
    private readonly string _tempDir;

    public KuroApiClientTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-api-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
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
            SocialLinks: [("Website", "https://pgr.kurogame.net/")]);

    private static byte[] GzipUtf8(string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(utf8, 0, utf8.Length);
        }

        return ms.ToArray();
    }

    private const string SampleIndexJson = """
        {
          "default": {
            "cdnList": [
              { "url": "https://cdn-low.example.com/", "P": 2177, "K1": 1, "K2": 1 },
              { "url": "https://cdn-high.example.com", "P": "13416", "K1": 1, "K2": 1 },
              { "url": "https://cdn-zero.example.com/", "P": 0, "K1": 1, "K2": 1 }
            ],
            "version": "4.9.0",
            "resources": "launcher/game/G143/4.9.1/resource.json",
            "resourcesBasePath": "launcher/game/G143/4.9.1/resources/",
            "config": {
              "version": "4.9.0",
              "indexFile": "launcher/game/G143/4.9.1/indexFile.json",
              "indexFileMd5": "abcdef1234567890",
              "baseUrl": "launcher/game/G143/4.9.1/",
              "size": "123456",
              "unCompressSize": 234567,
              "patchType": "krpdiff",
              "patchConfig": [
                {
                  "version": "4.8.0",
                  "indexFile": "launcher/patch/4.8.0_4.9.0/indexFile.json",
                  "indexFileMd5": "11112222",
                  "baseUrl": "launcher/patch/4.8.0_4.9.0/",
                  "size": 5000,
                  "unCompressSize": 9000,
                  "patchType": "krpdiff",
                  "ext": {
                    "maxFileSize": "2048"
                  }
                }
              ]
            }
          },
          "predownload": {
            "cdnList": [
              { "url": "https://cdn-high.example.com/", "P": 100, "K1": 1, "K2": 1 }
            ],
            "version": "4.10.0",
            "resources": "launcher/game/G143/4.10.0/resource.json",
            "resourcesBasePath": "launcher/game/G143/4.10.0/resources/"
          },
          "keyFileCheckList": ["PGR.exe", "PGR_Data/globalgamemanagers"],
          "hashCacheCheckAccSwitch": 1
        }
        """;

    [Fact]
    public void RegionPresets_ContainVerifiedGlobalAndCnDefaults()
    {
        Assert.Equal("PgrGlobal", PgrRegionDefinition.Global.ProfileName);
        Assert.Equal("G143", PgrRegionDefinition.Global.GameId);
        Assert.Equal("50015", PgrRegionDefinition.Global.DefaultAppId);
        Assert.Equal("LWdk9D2Ep9mpJmqBZZkcPBU2YNraEWBQ", PgrRegionDefinition.Global.DefaultToken);
        Assert.Equal("en", PgrRegionDefinition.Global.Language);
        Assert.Equal(
            ["https://prod-alicdn-gamestarter.kurogame.com", "https://prod-volcdn-gamestarter.kurogame.net"],
            PgrRegionDefinition.Global.DiscoveryHosts);

        Assert.Equal("PgrCn", PgrRegionDefinition.CnOfficial.ProfileName);
        Assert.Equal("G148", PgrRegionDefinition.CnOfficial.GameId);
        Assert.Equal("10012", PgrRegionDefinition.CnOfficial.DefaultAppId);
        Assert.Equal("RnIUKs3r59Csliu3N0rl5uRWWBOFDaJL", PgrRegionDefinition.CnOfficial.DefaultToken);
        Assert.Equal("zh-Hans", PgrRegionDefinition.CnOfficial.Language);
        Assert.Equal(
            ["https://prod-cn-alicdn-gamestarter.kurogame.com", "https://prod-volcdn-gamestarter.kurogame.xyz"],
            PgrRegionDefinition.CnOfficial.DiscoveryHosts);

        Assert.Equal(2, PgrRegionDefinition.AllRegions.Count);
    }

    [Fact]
    public async Task FetchGameIndexAsync_GzippedOctetStreamWithoutContentEncoding_SniffsMagicAndParses()
    {
        await using var server = new MockKuroServer();
        string path = "/launcher/game/G143/50015_TestToken123/index.json";
        byte[] gzBytes = GzipUtf8(SampleIndexJson);
        server.MapBytes(path, gzBytes, contentType: "application/octet-stream", supportsRange: false);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(server.BaseUri.ToString()), store);

        KuroIndexResponse index = await client.FetchGameIndexAsync(CancellationToken.None);

        Assert.NotNull(index.Default);
        Assert.Equal("4.9.0", index.Default.Version);
        Assert.Equal("launcher/game/G143/4.9.1/resource.json", index.Default.Resources);
        Assert.Equal(123456UL, index.Default.Config?.Size);
        Assert.Equal(2048UL, index.Default.Config?.PatchConfig?[0].Ext?.MaxFileSize);
        Assert.NotNull(index.Predownload);
        Assert.Equal("4.10.0", index.Predownload.Version);
        Assert.Equal(1, index.HashCacheCheckAccSwitch);
        Assert.NotNull(index.KeyFileCheckList);
        Assert.Equal(["PGR.exe", "PGR_Data/globalgamemanagers"], index.KeyFileCheckList);
    }

    [Fact]
    public async Task FetchGameIndexAsync_PlainUtf8Json_ParsesSuccessfully()
    {
        await using var server = new MockKuroServer();
        string path = "/launcher/game/G143/50015_TestToken123/index.json";
        server.MapJson(path, SampleIndexJson, gzip: false);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(server.BaseUri.ToString()), store);

        KuroIndexResponse index = await client.FetchGameIndexAsync(CancellationToken.None);

        Assert.NotNull(index.Default);
        Assert.Equal("4.9.0", index.Default.Version);
        Assert.Equal(3, index.Default.CdnList?.Length);
    }

    [Fact]
    public async Task FetchGameIndexAsync_DiscoveryHostFailover_FailsOverFrom500To200()
    {
        await using var host1 = new MockKuroServer();
        await using var host2 = new MockKuroServer();
        string path = "/launcher/game/G143/50015_TestToken123/index.json";

        host1.MapStatus(path, 500, "Internal Server Error");
        host2.MapJson(path, SampleIndexJson, gzip: true);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(host1.BaseUri.ToString(), host2.BaseUri.ToString()), store);

        KuroIndexResponse index = await client.FetchGameIndexAsync(CancellationToken.None);

        Assert.Equal("4.9.0", index.Default?.Version);
        Assert.Equal(1, host1.GetRequestCount(path));
        Assert.Equal(1, host2.GetRequestCount(path));
    }

    [Theory]
    [InlineData(403, "Forbidden")]
    [InlineData(404, "Not Found")]
    [InlineData(404, "<Error><Code>NoSuchKey</Code><Message>The specified key does not exist.</Message></Error>")]
    [InlineData(200, "<Error><Code>NoSuchKey</Code><Message>The specified key does not exist.</Message></Error>")]
    [InlineData(200, "{ invalid json")]
    public async Task FetchGameIndexAsync_TokenInvalidResponses_ThrowsKuroTokenInvalidExceptionWithActionableMessage(
        int statusCode,
        string body)
    {
        await using var server = new MockKuroServer();
        string path = "/launcher/game/G143/50015_TestToken123/index.json";
        server.MapStatus(path, statusCode, body);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(server.BaseUri.ToString()), store);

        KuroTokenInvalidException ex = await Assert.ThrowsAsync<KuroTokenInvalidException>(
            () => client.FetchGameIndexAsync(CancellationToken.None));

        Assert.Equal("PgrTest", ex.RegionProfileName);
        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Contains(path, ex.FailedUrl, StringComparison.Ordinal);
        Assert.Contains("api.token_override", ex.Message, StringComparison.Ordinal);
        Assert.Contains("api.discovery_url_override", ex.Message, StringComparison.Ordinal);
        Assert.Contains("pgr-plugin-settings.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OrderCdnRoots_SortsDescendingByWeightP_PutsZeroFallbackLast_FiltersAndDeduplicates()
    {
        KuroCdnNode[] nodes =
        [
            new() { Url = "https://cdn-zero.example.com", P = 0 },
            new() { Url = "not-a-valid-url", P = 99999 },
            new() { Url = "ftp://unsupported.example.com/", P = 50000 },
            new() { Url = "https://cdn-mid.example.com/", P = 2177 },
            new() { Url = "https://cdn-high.example.com", P = 13416 },
            new() { Url = "HTTPS://CDN-HIGH.EXAMPLE.COM/", P = 100 },
            new() { Url = "https://cdn-neg.example.com/", P = -1 },
            new() { Url = "   ", P = 999 }
        ];

        string[] ordered = KuroApiClient.OrderCdnRoots(nodes);

        Assert.Equal(
            [
                "https://cdn-high.example.com/",
                "https://cdn-mid.example.com/",
                "https://cdn-zero.example.com/",
                "https://cdn-neg.example.com/"
            ],
            ordered);
    }

    [Fact]
    public void BuildCdnUri_PreservesBasePathAndNormalizesSlashes()
    {
        Uri uri1 = KuroApiClient.BuildCdnUri("https://cdn.example.com/sub", "/zip/4.9.1/resource.json");
        Uri uri2 = KuroApiClient.BuildCdnUri("https://cdn.example.com/sub/", @"zip\4.9.1\resource.json");

        Assert.Equal("https://cdn.example.com/sub/zip/4.9.1/resource.json", uri1.AbsoluteUri);
        Assert.Equal("https://cdn.example.com/sub/zip/4.9.1/resource.json", uri2.AbsoluteUri);
    }

    [Fact]
    public async Task FetchFromCdnJsonAsync_FailsOverFrom503To200_NeverTouchesDiscoveryHost()
    {
        await using var discoveryHost = new MockKuroServer();
        await using var cdn1 = new MockKuroServer();
        await using var cdn2 = new MockKuroServer();

        const string resourceRelativePath = "launcher/game/G143/4.9.1/resource.json";
        const string resourceJson = """
            {
              "resource": [
                {
                  "dest": "PGR.exe",
                  "md5": "d41d8cd98f00b204e9800998ecf8427e",
                  "size": "1024",
                  "chunkInfos": [
                    { "start": 0, "end": 511, "md5": "aaaa" },
                    { "start": 512, "end": 1023, "md5": "bbbb" }
                  ]
                }
              ]
            }
            """;

        cdn1.MapStatus("/" + resourceRelativePath, 503, "Service Unavailable");
        cdn2.MapBytes("/" + resourceRelativePath, GzipUtf8(resourceJson), "application/octet-stream", supportsRange: false);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(discoveryHost.BaseUri.ToString()), store);

        string[] cdns = KuroApiClient.OrderCdnRoots(
        [
            new KuroCdnNode { Url = cdn2.BaseUri.ToString(), P = 100 },
            new KuroCdnNode { Url = cdn1.BaseUri.ToString(), P = 500 }
        ]);

        KuroResourceIndex result = await client.FetchFromCdnJsonAsync(
            cdns,
            resourceRelativePath,
            PgrJsonContext.Default.KuroResourceIndex,
            CancellationToken.None);

        Assert.NotNull(result.Resource);
        Assert.Single(result.Resource);
        Assert.Equal("PGR.exe", result.Resource[0].Dest);
        Assert.Equal(1024UL, result.Resource[0].Size);
        Assert.Equal(2, result.Resource[0].ChunkInfos?.Length);
        Assert.Equal(1, cdn1.GetRequestCount("/" + resourceRelativePath));
        Assert.Equal(1, cdn2.GetRequestCount("/" + resourceRelativePath));
        Assert.Equal(0, discoveryHost.GetRequestCount("/" + resourceRelativePath));
    }

    [Fact]
    public async Task FetchGameIndexAsync_HonorsTokenAppIdAndDiscoveryUrlOverrides()
    {
        await using var defaultHost = new MockKuroServer();
        await using var overrideHost = new MockKuroServer();

        const string defaultPath = "/launcher/game/G143/50015_TestToken123/index.json";
        const string overridePath = "/launcher/game/G143/77777_RotatedTokenXYZ/index.json";

        defaultHost.MapStatus(defaultPath, 403, "Stale token");
        overrideHost.MapJson(overridePath, SampleIndexJson, gzip: false);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        PgrRegionDefinition region = CreateMockRegion(defaultHost.BaseUri.ToString());
        store.SavePresetSettings(
            region.ProfileName,
            new PgrPresetUserSettings
            {
                TokenOverride = "RotatedTokenXYZ",
                AppIdOverride = "77777",
                DiscoveryUrlOverride = overrideHost.BaseUri.ToString()
            });

        var client = new KuroApiClient(http, region, store);
        KuroIndexResponse index = await client.FetchGameIndexAsync(CancellationToken.None);

        Assert.Equal("4.9.0", index.Default?.Version);
        Assert.Equal(0, defaultHost.GetRequestCount(defaultPath));
        Assert.Equal(0, defaultHost.GetRequestCount(overridePath));
        Assert.Equal(1, overrideHost.GetRequestCount(overridePath));
    }

    [Fact]
    public async Task FetchMediaAndInformationEndpoints_ParseDtosAndReturnNullOn404()
    {
        await using var server = new MockKuroServer();
        const string launcherIndexPath = "/launcher/launcher/50015_TestToken123/G143/index.json";
        const string bgPath = "/launcher/50015_TestToken123/G143/background/bg001/en.json";
        const string infoPath = "/launcher/50015_TestToken123/G143/information/en.json";

        server.MapJson(launcherIndexPath, """
            {
              "functionCode": {
                "background": "bg001",
                "backgroundSwitch": 1
              }
            }
            """);

        server.MapJson(bgPath, """
            {
              "functionSwitch": 1,
              "backgroundFile": "https://cdn.example.com/bg.mp4",
              "backgroundFileType": 2,
              "firstFrameImage": "https://cdn.example.com/bg.png",
              "slogan": "https://cdn.example.com/logo.png"
            }
            """);

        server.MapJson(infoPath, """
            {
              "guidance": {
                "activity": {
                  "desc": "Events",
                  "contents": [
                    { "content": "Patch Event", "jumpUrl": "https://example.com/ev", "time": "2026-12-01" }
                  ]
                },
                "notice": {
                  "desc": "Notices",
                  "contents": []
                },
                "news": {
                  "desc": "News",
                  "contents": []
                }
              },
              "slideshow": [
                { "url": "https://cdn.example.com/slide1.png", "jumpUrl": "https://example.com/s1", "carouselNotes": "Banner", "md5": "abc" }
              ]
            }
            """);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(server.BaseUri.ToString()), store);

        KuroLauncherIndexResponse? launcherIdx = await client.FetchLauncherIndexAsync(CancellationToken.None);
        Assert.Equal("bg001", launcherIdx?.FunctionCode?.Background);

        KuroBackgroundResponse? bg = await client.FetchBackgroundAsync("bg001", CancellationToken.None);
        Assert.Equal(2, bg?.BackgroundFileType);
        Assert.Equal("https://cdn.example.com/bg.mp4", bg?.BackgroundFile);
        Assert.Equal("https://cdn.example.com/logo.png", bg?.Slogan);

        KuroBackgroundResponse? missingBg = await client.FetchBackgroundAsync("missing", CancellationToken.None);
        Assert.Null(missingBg);

        KuroInformationResponse? info = await client.FetchInformationAsync(CancellationToken.None);
        Assert.Equal("Patch Event", info?.Guidance?.Activity?.Contents?[0].Content);
        Assert.Single(info?.Slideshow ?? []);
    }

    [Theory]
    [InlineData("https://evil.example/payload")]
    [InlineData("http://evil.example/payload")]
    [InlineData("//evil.example/payload")]
    [InlineData(@"\\evil.example\payload")]
    [InlineData("../escape")]
    [InlineData("sub/../../escape")]
    [InlineData("sub/%2e%2e/escape")]
    [InlineData("bad\0path")]
    public void BuildCdnUri_UnsafeHostRedirectionOrTraversal_ThrowsInvalidDataException(string maliciousRelativePath)
    {
        Assert.Throws<InvalidDataException>(() =>
            KuroApiClient.BuildCdnUri("https://cdn.example.com/sub/", maliciousRelativePath));
    }

    [Fact]
    public async Task FetchJsonRequests_SendAcceptEncodingGzipHeader_AndSniffGzipMagic()
    {
        await using var server = new MockKuroServer();
        var acceptEncodingHeaders = new System.Collections.Generic.List<string?>();

        byte[] GzipBytes(string text)
        {
            byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(text);
            using var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(utf8, 0, utf8.Length);
            }

            return ms.ToArray();
        }

        async Task WriteGzipWithoutHeader(HttpListenerContext ctx, string json)
        {
            acceptEncodingHeaders.Add(ctx.Request.Headers["Accept-Encoding"]);
            byte[] gz = GzipBytes(json);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength64 = gz.Length;
            await ctx.Response.OutputStream.WriteAsync(gz).ConfigureAwait(false);
        }

        server.MapHandler("/launcher/game/G143/50015_TestToken123/index.json", ctx => WriteGzipWithoutHeader(ctx, SampleIndexJson));
        server.MapHandler("/launcher/50015_TestToken123/G143/information/en.json", ctx => WriteGzipWithoutHeader(ctx, """{ "slideshow": [] }"""));
        server.MapHandler("/cdn/resource.json", ctx => WriteGzipWithoutHeader(ctx, """{ "resource": [] }"""));

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_tempDir);
        var client = new KuroApiClient(http, CreateMockRegion(server.BaseUri.ToString()), store);

        KuroIndexResponse index = await client.FetchGameIndexAsync(CancellationToken.None);
        KuroInformationResponse? info = await client.FetchInformationAsync(CancellationToken.None);
        KuroResourceIndex res = await client.FetchFromCdnJsonAsync(
            [server.BaseUri.ToString()],
            "cdn/resource.json",
            PgrJsonContext.Default.KuroResourceIndex,
            CancellationToken.None);

        Assert.Equal("4.9.0", index.Default?.Version);
        Assert.NotNull(info);
        Assert.NotNull(res.Resource);
        Assert.Equal(3, acceptEncodingHeaders.Count);
        Assert.All(acceptEncodingHeaders, header => Assert.Contains("gzip", header ?? string.Empty, StringComparison.OrdinalIgnoreCase));
    }
}
