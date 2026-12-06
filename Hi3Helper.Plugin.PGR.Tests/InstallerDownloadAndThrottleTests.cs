using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.Core.Update;
using Hi3Helper.Plugin.PGR.Management;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Tests.Infrastructure;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

[CollectionDefinition("PluginInstallerStaticCallbacks")]
public sealed class PluginInstallerStaticCallbacksCollection;

[Collection("PluginInstallerStaticCallbacks")]
public sealed partial class InstallerDownloadAndThrottleTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsDir;
    private readonly string _cacheDir;
    private readonly string _gameDir;

    public InstallerDownloadAndThrottleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-dl-tests-{Guid.NewGuid():N}");
        _settingsDir = Path.Combine(_tempDir, "settings");
        _cacheDir = Path.Combine(_tempDir, "cache");
        _gameDir = Path.Combine(_tempDir, "game");
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_cacheDir);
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
            SocialLinks: [("Website", "https://pgr.kurogame.net/")]);

    private static string Md5Hex(byte[] data) =>
        Convert.ToHexStringLower(MD5.HashData(data));

    private static byte[] CreateDeterministicBytes(int length, byte seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + seed) & 0xFF);
        }

        return data;
    }

    [Fact]
    public async Task StartInstall_FreshInstallWithZeroByteAndMultiKbFiles_SucceedsAndWritesConfig()
    {
        await using var server = new MockKuroServer();

        byte[] exeBytes = CreateDeterministicBytes(48 * 1024, 1);
        byte[] pakBytes = CreateDeterministicBytes(72 * 1024, 7);
        byte[] emptyBytes = [];
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.9.1}");

        string exeMd5 = Md5Hex(exeBytes);
        string pakMd5 = Md5Hex(pakBytes);
        string emptyMd5 = Md5Hex(emptyBytes);
        string versionMd5 = Md5Hex(versionBytes);
        Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", emptyMd5);

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [
                  { "url": "{{server.BaseUri}}", "P": 1000, "K1": 1, "K2": 1 }
                ],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/",
                "config": {
                  "version": "4.9.0"
                }
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{exeMd5.ToUpperInvariant()}}", "size": {{exeBytes.Length}} },
                { "dest": "PGR_Data/data.unity3d", "md5": "{{pakMd5}}", "size": {{pakBytes.Length}} },
                { "dest": "PGR_Data/empty.marker", "md5": "{{emptyMd5}}", "size": 0 },
                { "dest": "version.json", "md5": "{{versionMd5}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/4.9.1/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR.exe", exeBytes);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR_Data/data.unity3d", pakBytes);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/version.json", versionBytes);
        // Intentionally return 416/404 if someone wrongly tries to GET the 0-byte file with Range
        server.MapStatus("/launcher/game/G143/4.9.1/resources/PGR_Data/empty.marker", 416);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        var states = new List<InstallProgressState>();
        var progressSnapshots = new List<InstallProgress>();

        await installer.InitializeAsync(CancellationToken.None);
        long totalSize = await installer.GetGameSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
        Assert.Equal(exeBytes.Length + pakBytes.Length + versionBytes.Length, totalSize);

        await installer.StartInstallInternalAsync(
            (in InstallProgress p) => progressSnapshots.Add(p),
            state => states.Add(state),
            CancellationToken.None);

        Assert.Equal(exeBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(pakBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "data.unity3d")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "empty.marker")));
        Assert.Equal(versionBytes, File.ReadAllBytes(Path.Combine(_gameDir, "version.json")));
        Assert.Equal(0, server.GetRequestCount("/launcher/game/G143/4.9.1/resources/PGR_Data/empty.marker"));

        Assert.Contains(InstallProgressState.Completed, states);
        Assert.NotEmpty(progressSnapshots);
        InstallProgress final = progressSnapshots[^1];
        Assert.Equal(totalSize, final.DownloadedBytes);
        Assert.Equal(totalSize, final.TotalBytesToDownload);
        Assert.Equal(4, final.DownloadedCount);
        Assert.Equal(4, final.TotalCountToDownload);

        gm.IsGameInstalled(out bool installed);
        gm.GetCurrentGameVersion(out GameVersion installedVersion);
        Assert.True(installed);
        Assert.Equal(new GameVersion("4.9.1"), installedVersion);
        Assert.True(File.Exists(Path.Combine(_gameDir, "launcherDownloadConfig.json")));
        Assert.Empty(Directory.GetFiles(_gameDir, "*.pgrdl", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DownloadFileWithResume_206PartialContent_OnlyFetchesRemainingBytes()
    {
        await using var server = new MockKuroServer();
        byte[] payload = CreateDeterministicBytes(64 * 1024, 13);
        string expectedMd5 = Md5Hex(payload);

        string? capturedRangeHeader = null;
        server.MapHandler("/files/bundle.bin", async ctx =>
        {
            capturedRangeHeader = ctx.Request.Headers["Range"];
            Assert.Equal("bytes=24576-", capturedRangeHeader);

            int start = 24576;
            int len = payload.Length - start;
            ctx.Response.StatusCode = (int)HttpStatusCode.PartialContent;
            ctx.Response.Headers["Accept-Ranges"] = "bytes";
            ctx.Response.Headers["Content-Range"] = $"bytes {start}-{payload.Length - 1}/{payload.Length}";
            ctx.Response.ContentLength64 = len;
            await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(start, len)).ConfigureAwait(false);
        });

        string destPath = Path.Combine(_gameDir, "bundle.bin");
        File.WriteAllBytes(destPath + ".pgrdl", payload[..24576]);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long deltaSum = 0;
        await installer.DownloadFileWithResumeAsync(
            [server.BaseUri.ToString()],
            "files/bundle.bin",
            destPath,
            payload.Length,
            expectedMd5,
            null,
            nint.Zero,
            delta => deltaSum += delta,
            CancellationToken.None);

        Assert.Equal("bytes=24576-", capturedRangeHeader);
        Assert.Equal(payload.Length - 24576, deltaSum);
        Assert.Equal(payload, File.ReadAllBytes(destPath));
        Assert.False(File.Exists(destPath + ".pgrdl"));
    }

    [Fact]
    public async Task DownloadFileWithResume_ServerIgnoresRangeAndReturns200Ok_TruncatesCleanly()
    {
        await using var server = new MockKuroServer();
        byte[] payload = CreateDeterministicBytes(40 * 1024, 29);
        string expectedMd5 = Md5Hex(payload);

        server.MapBytes("/files/fullonly.bin", payload, supportsRange: false);

        string destPath = Path.Combine(_gameDir, "fullonly.bin");
        // Seed .pgrdl with stale/partial bytes to ensure 200 OK truncates back to 0 instead of appending!
        byte[] stalePrefix = CreateDeterministicBytes(12 * 1024, 99);
        File.WriteAllBytes(destPath + ".pgrdl", stalePrefix);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long netDelta = stalePrefix.Length;
        await installer.DownloadFileWithResumeAsync(
            [server.BaseUri.ToString()],
            "files/fullonly.bin",
            destPath,
            payload.Length,
            expectedMd5,
            null,
            nint.Zero,
            delta => netDelta += delta,
            CancellationToken.None);

        byte[] actual = File.ReadAllBytes(destPath);
        Assert.Equal(payload.Length, actual.Length);
        Assert.Equal(expectedMd5, Md5Hex(actual));
        Assert.Equal(payload.Length, netDelta);
    }

    [Fact]
    public async Task DownloadFileWithResume_416AndCdnFailover_RecoverCleanly()
    {
        await using var serverBadCdn = new MockKuroServer();
        await using var serverGoodCdn = new MockKuroServer();

        byte[] payload = CreateDeterministicBytes(32 * 1024, 41);
        string expectedMd5 = Md5Hex(payload);

        serverBadCdn.MapStatus("/files/asset.bin", 503);
        int goodCalls = 0;
        serverGoodCdn.MapHandler("/files/asset.bin", async ctx =>
        {
            int call = Interlocked.Increment(ref goodCalls);
            if (call == 1 && !string.IsNullOrEmpty(ctx.Request.Headers["Range"]))
            {
                ctx.Response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
                ctx.Response.Headers["Content-Range"] = $"bytes */{payload.Length}";
                ctx.Response.ContentLength64 = 0;
                return;
            }

            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.ContentLength64 = payload.Length;
            await ctx.Response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
        });

        string destPath = Path.Combine(_gameDir, "asset.bin");
        File.WriteAllBytes(destPath + ".pgrdl", CreateDeterministicBytes(8192, 3));

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(serverGoodCdn.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        await installer.DownloadFileWithResumeAsync(
            [serverBadCdn.BaseUri.ToString(), serverGoodCdn.BaseUri.ToString()],
            "files/asset.bin",
            destPath,
            payload.Length,
            expectedMd5,
            null,
            nint.Zero,
            null,
            CancellationToken.None);

        Assert.Equal(1, serverBadCdn.GetRequestCount("/files/asset.bin"));
        Assert.Equal(2, goodCalls);
        Assert.Equal(payload, File.ReadAllBytes(destPath));
    }

    [Fact]
    public async Task SpeedLimiterAndPerFileProgress_UnmanagedCallbacksInvokedEndToEnd()
    {
        TestExports.EnsureInitialized();

        await using var server = new MockKuroServer();
        byte[] payload = CreateDeterministicBytes(96 * 1024, 55);
        string expectedMd5 = Md5Hex(payload);
        server.MapBytes("/files/throttled.bin", payload);

        ResetCallbackCounters();
        RegisterTestCallbacks();

        nint throttleCtx = nint.Zero;
        try
        {
            throttleCtx = Hi3Helper.Plugin.Core.Utility.SpeedLimiterService.CreateServiceContext();
            Assert.NotEqual(nint.Zero, throttleCtx);
            Volatile.Write(ref _activeThrottleContext, throttleCtx);

            using HttpClient http = CreateNoAutoDecompressHttpClient();
            var store = new PgrPluginSettingsStore(_settingsDir);
            using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
            using var installer = new PgrGameInstaller(gm, http, _cacheDir);

            string destPath = Path.Combine(_gameDir, "throttled.bin");
            await installer.DownloadFileWithResumeAsync(
                [server.BaseUri.ToString()],
                "files/throttled.bin",
                destPath,
                payload.Length,
                expectedMd5,
                null,
                throttleCtx,
                null,
                CancellationToken.None);

            Assert.Equal(payload, File.ReadAllBytes(destPath));
            Assert.True(_throttleCallCount > 0, "Expected SpeedLimiterService callback to be invoked.");
            Assert.Equal(payload.Length, _throttledBytesTotal);

            List<(long Downloaded, long Total)> recorded = [.. _perFileEvents];
            Assert.NotEmpty(recorded);

            long prev = -1;
            foreach ((long downloaded, long total) in recorded)
            {
                Assert.Equal(payload.Length, total);
                Assert.True(downloaded >= prev, $"Per-file progress went backwards: {downloaded} < {prev}");
                prev = downloaded;
            }

            Assert.Equal(payload.Length, recorded[^1].Downloaded);
            Assert.Equal(payload.Length, recorded[^1].Total);
        }
        finally
        {
            Volatile.Write(ref _activeThrottleContext, nint.Zero);
            if (throttleCtx != nint.Zero)
            {
                Hi3Helper.Plugin.Core.Utility.SpeedLimiterService.FreeServiceContext(throttleCtx);
            }

            UnregisterTestCallbacks();
        }
    }

    [Fact]
    public async Task DownloadFileWithResume_Cdn1ThrowsOperationCanceledOnTimeout_FailsOverToCdn2()
    {
        byte[] payload = CreateDeterministicBytes(16 * 1024, 67);
        string expectedMd5 = Md5Hex(payload);

        int cdn1Hits = 0;
        int cdn2Hits = 0;
        using var handler = new DelegatingMockHandler(request =>
        {
            if (request.RequestUri!.Host == "cdn1.example.invalid")
            {
                Interlocked.Increment(ref cdn1Hits);
                throw new OperationCanceledException("Simulated internal read timeout");
            }

            Interlocked.Increment(ref cdn2Hits);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            });
        });

        using var http = new HttpClient(handler);
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://cdn1.example.invalid/"), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        string destPath = Path.Combine(_gameDir, "failover_oce.bin");
        await installer.DownloadFileWithResumeAsync(
            ["https://cdn1.example.invalid/", "https://cdn2.example.invalid/"],
            "files/failover_oce.bin",
            destPath,
            payload.Length,
            expectedMd5,
            null,
            nint.Zero,
            null,
            CancellationToken.None);

        Assert.Equal(1, cdn1Hits);
        Assert.Equal(1, cdn2Hits);
        Assert.Equal(payload, File.ReadAllBytes(destPath));

        // Verify external user cancellation still propagates without failing over
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.DownloadFileWithResumeAsync(
                ["https://cdn1.example.invalid/", "https://cdn2.example.invalid/"],
                "files/cancelled.bin",
                Path.Combine(_gameDir, "cancelled.bin"),
                payload.Length,
                expectedMd5,
                null,
                nint.Zero,
                null,
                cts.Token));
        Assert.Equal(1, cdn2Hits);
    }

    [Fact]
    public async Task DownloadUnlistedFile_SingleGetPerAttempt_OperationCanceledFailover_AndRetryDeltaRewind()
    {
        byte[] payload = CreateDeterministicBytes(12 * 1024, 83);
        int cdn1Hits = 0;
        int cdn2Hits = 0;

        using var handler = new DelegatingMockHandler(request =>
        {
            if (request.RequestUri!.Host == "cdn1.example.invalid")
            {
                Interlocked.Increment(ref cdn1Hits);
                throw new OperationCanceledException("Simulated CDN1 timeout");
            }

            int hit = Interlocked.Increment(ref cdn2Hits);
            if (hit == 1)
            {
                // Return a stream that yields 2048 bytes and then throws IOException mid-stream so RetryableCopyToStreamTask retries.
                var partialThenFail = new PartialFailStream(payload[..2048]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(partialThenFail)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            });
        });

        using var http = new HttpClient(handler);
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://cdn1.example.invalid/"), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        string destPath = Path.Combine(_gameDir, "unlisted.krpdiff");
        long netDelta = 0;
        await installer.DownloadUnlistedFileAsync(
            ["https://cdn1.example.invalid/", "https://cdn2.example.invalid/"],
            "files/unlisted.krpdiff",
            destPath,
            nint.Zero,
            delta => netDelta += delta,
            CancellationToken.None);

        Assert.Equal(1, cdn1Hits);
        // 1 failed partial stream attempt + 1 successful retry = 2 total GETs on cdn2 (no redundant pre-GET).
        Assert.Equal(2, cdn2Hits);
        Assert.Equal(payload.Length, netDelta);
        Assert.Equal(payload, File.ReadAllBytes(destPath));
    }

    [Fact]
    public async Task GetGameSize_Install_UsesIndexConfigSizeWithoutFetchingResourceJson()
    {
        await using var server = new MockKuroServer();
        const ulong expectedConfigSize = 68_417_752_404UL;

        string fastIndexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000, "K1": 1, "K2": 1 }],
                "version": "4.9.0",
                "resources": "cdn/resource.json",
                "resourcesBasePath": "cdn/resources/",
                "config": { "version": "4.9.0", "size": {{expectedConfigSize}} }
              }
            }
            """;

        byte[] exeBytes = CreateDeterministicBytes(1024, 5);
        byte[] dataBytes = CreateDeterministicBytes(2048, 6);
        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(exeBytes)}}", "size": {{exeBytes.Length}} },
                { "dest": "PGR_Data/data.unity3d", "md5": "{{Md5Hex(dataBytes)}}", "size": {{dataBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", fastIndexJson);
        server.MapJson("/cdn/resource.json", resourceJson);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long fastSize = await installer.GetGameSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
        Assert.Equal((long)expectedConfigSize, fastSize);
        Assert.Equal(0, server.GetRequestCount("/cdn/resource.json"));

        // When config.size is absent/0, fall back to resource.json sum.
        string fallbackIndexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000, "K1": 1, "K2": 1 }],
                "version": "4.9.0",
                "resources": "cdn/resource.json",
                "resourcesBasePath": "cdn/resources/",
                "config": { "version": "4.9.0", "size": 0 }
              }
            }
            """;
        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", fallbackIndexJson);
        gm.InvalidateCache();
        installer.InvalidateResourceCache();

        long fallbackSize = await installer.GetGameSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
        Assert.Equal(exeBytes.Length + dataBytes.Length, fallbackSize);
        Assert.Equal(1, server.GetRequestCount("/cdn/resource.json"));
    }

    [Fact]
    public async Task LoadChannelResources_CachesParsedResourceJsonAcrossCalls_AndInvalidatesOnReset()
    {
        await using var server = new MockKuroServer();
        byte[] exeBytes = CreateDeterministicBytes(1024, 9);
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), exeBytes);

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000, "K1": 1, "K2": 1 }],
                "version": "4.9.0",
                "resources": "cdn/resource.json",
                "resourcesBasePath": "cdn/resources/",
                "config": { "version": "4.9.0", "size": {{exeBytes.Length}} }
              }
            }
            """;
        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(exeBytes)}}", "size": {{exeBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/cdn/resource.json", resourceJson);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long dl1 = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
        long dl2 = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);

        Assert.Equal(exeBytes.Length, dl1);
        Assert.Equal(exeBytes.Length, dl2);
        Assert.Equal(1, server.GetRequestCount("/cdn/resource.json"));

        gm.InvalidateCache();
        long dl3 = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
        Assert.Equal(exeBytes.Length, dl3);
        Assert.Equal(2, server.GetRequestCount("/cdn/resource.json"));
    }

    [Fact]
    public async Task DownloadFileWithResume_ChunkInfos_RefetchesOnlyCorruptedChunkAndPreservesIntactChunks()
    {
        await using var server = new MockKuroServer();
        const int chunkSize = 16 * 1024;
        byte[] payload = CreateDeterministicBytes(chunkSize * 3, 71);
        string expectedFileMd5 = Md5Hex(payload);

        var chunkInfos = new KuroChunkInfo[]
        {
            new() { Start = 0, End = chunkSize - 1, Md5 = Md5Hex(payload[..chunkSize]) },
            new() { Start = chunkSize, End = (chunkSize * 2) - 1, Md5 = Md5Hex(payload[chunkSize..(chunkSize * 2)]) },
            new() { Start = chunkSize * 2, End = (chunkSize * 3) - 1, Md5 = Md5Hex(payload[(chunkSize * 2)..]) }
        };

        var requestedRanges = new ConcurrentQueue<string>();
        server.MapHandler("/files/chunked.bin", async ctx =>
        {
            string rangeHeader = ctx.Request.Headers["Range"] ?? string.Empty;
            requestedRanges.Enqueue(rangeHeader);

            Assert.Equal($"bytes=0-{chunkSize - 1}", rangeHeader);

            ctx.Response.StatusCode = (int)HttpStatusCode.PartialContent;
            ctx.Response.Headers["Accept-Ranges"] = "bytes";
            ctx.Response.Headers["Content-Range"] = $"bytes 0-{chunkSize - 1}/{payload.Length}";
            ctx.Response.ContentLength64 = chunkSize;
            await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(0, chunkSize)).ConfigureAwait(false);
        });

        string destPath = Path.Combine(_gameDir, "chunked.bin");
        byte[] seeded = (byte[])payload.Clone();
        // Corrupt only chunk 0 while keeping chunks 1 and 2 intact on disk.
        Array.Fill(seeded, (byte)0xFF, 0, chunkSize);
        File.WriteAllBytes(destPath + ".pgrdl", seeded);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long aggregateTracked = payload.Length; // Simulates pre-seeded .pgrdl length before download
        await installer.DownloadFileWithResumeAsync(
            [server.BaseUri.ToString()],
            "files/chunked.bin",
            destPath,
            payload.Length,
            expectedFileMd5,
            chunkInfos,
            nint.Zero,
            delta => Interlocked.Add(ref aggregateTracked, delta),
            CancellationToken.None);

        Assert.Single(requestedRanges);
        Assert.Equal(payload, File.ReadAllBytes(destPath));
        Assert.Equal(payload.Length, aggregateTracked);
        Assert.False(File.Exists(destPath + ".pgrdl"));
    }

    [Fact]
    public async Task DownloadFileWithResume_ChunkedTransient503AndMidStreamDrop_RetriesSameChunkWithoutRestartingPriorChunks()
    {
        const int chunkSize = 16 * 1024;
        byte[] payload = CreateDeterministicBytes(chunkSize * 3, 101);
        string expectedFileMd5 = Md5Hex(payload);

        var chunkInfos = new KuroChunkInfo[]
        {
            new() { Start = 0, End = chunkSize - 1, Md5 = Md5Hex(payload[..chunkSize]) },
            new() { Start = chunkSize, End = (chunkSize * 2) - 1, Md5 = Md5Hex(payload[chunkSize..(chunkSize * 2)]) },
            new() { Start = chunkSize * 2, End = (chunkSize * 3) - 1, Md5 = Md5Hex(payload[(chunkSize * 2)..]) }
        };

        var requestedRanges = new ConcurrentQueue<string>();
        int chunk0Hits = 0;
        int chunk1Hits = 0;
        int chunk2Hits = 0;

        using var handler = new DelegatingMockHandler(request =>
        {
            string range = request.Headers.Range?.ToString() ?? string.Empty;
            requestedRanges.Enqueue(range);

            if (range == $"bytes=0-{chunkSize - 1}")
            {
                Interlocked.Increment(ref chunk0Hits);
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[..chunkSize])
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, chunkSize - 1, payload.Length);
                return Task.FromResult(resp);
            }

            if (range == $"bytes={chunkSize}-{(chunkSize * 2) - 1}")
            {
                int hit = Interlocked.Increment(ref chunk1Hits);
                if (hit == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }

                // Second attempt yields 4096 bytes then throws mid-stream so next retry resumes from +4096.
                const int partialBytes = 4096;
                var partialResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new PartialFailStream(payload[chunkSize..(chunkSize + partialBytes)]))
                };
                partialResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(chunkSize, (chunkSize * 2) - 1, payload.Length);
                return Task.FromResult(partialResp);
            }

            if (range == $"bytes={chunkSize + 4096}-{(chunkSize * 2) - 1}")
            {
                Interlocked.Increment(ref chunk1Hits);
                var resumeResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[(chunkSize + 4096)..(chunkSize * 2)])
                };
                resumeResp.Content.Headers.ContentRange = new ContentRangeHeaderValue(chunkSize + 4096, (chunkSize * 2) - 1, payload.Length);
                return Task.FromResult(resumeResp);
            }

            if (range == $"bytes={chunkSize * 2}-{(chunkSize * 3) - 1}")
            {
                Interlocked.Increment(ref chunk2Hits);
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[(chunkSize * 2)..])
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(chunkSize * 2, (chunkSize * 3) - 1, payload.Length);
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });

        using var http = new HttpClient(handler);
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://cdn.example.invalid/"), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir)
        {
            ChunkAttemptTimeout = TimeSpan.FromMilliseconds(150),
            ChunkRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        string destPath = Path.Combine(_gameDir, "chunked_retry.bin");
        long aggregateTracked = 0;
        await installer.DownloadFileWithResumeAsync(
            ["https://cdn.example.invalid/"],
            "files/chunked_retry.bin",
            destPath,
            payload.Length,
            expectedFileMd5,
            chunkInfos,
            nint.Zero,
            delta => Interlocked.Add(ref aggregateTracked, delta),
            CancellationToken.None);

        Assert.Equal(1, chunk0Hits);
        Assert.Equal(3, chunk1Hits);
        Assert.Equal(1, chunk2Hits);
        Assert.Equal(
            [
                $"bytes=0-{chunkSize - 1}",
                $"bytes={chunkSize}-{(chunkSize * 2) - 1}",
                $"bytes={chunkSize}-{(chunkSize * 2) - 1}",
                $"bytes={chunkSize + 4096}-{(chunkSize * 2) - 1}",
                $"bytes={chunkSize * 2}-{(chunkSize * 3) - 1}"
            ],
            requestedRanges.ToArray());
        Assert.Equal(payload, File.ReadAllBytes(destPath));
        Assert.Equal(payload.Length, aggregateTracked);
        Assert.False(File.Exists(destPath + ".pgrdl"));
    }

    [Fact]
    public async Task DownloadFileWithResume_ChunkedStallTimeout_RetriesAndCompletes()
    {
        await using var server = new MockKuroServer();
        const int chunkSize = 16 * 1024;
        byte[] payload = CreateDeterministicBytes(chunkSize * 2, 107);
        string expectedFileMd5 = Md5Hex(payload);

        var chunkInfos = new KuroChunkInfo[]
        {
            new() { Start = 0, End = chunkSize - 1, Md5 = Md5Hex(payload[..chunkSize]) },
            new() { Start = chunkSize, End = (chunkSize * 2) - 1, Md5 = Md5Hex(payload[chunkSize..]) }
        };

        int chunk0Hits = 0;
        int chunk1Hits = 0;
        var chunk0RetryArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunk1RetryArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        server.MapHandler("/files/stalled_chunked.bin", async ctx =>
        {
            string range = ctx.Request.Headers["Range"] ?? string.Empty;
            if (range == $"bytes=0-{chunkSize - 1}")
            {
                int hit = Interlocked.Increment(ref chunk0Hits);
                if (hit == 1)
                {
                    await Task.WhenAny(chunk0RetryArrived.Task, Task.Delay(2000)).ConfigureAwait(false);
                    return;
                }

                chunk0RetryArrived.TrySetResult();
                ctx.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                ctx.Response.Headers["Content-Range"] = $"bytes 0-{chunkSize - 1}/{payload.Length}";
                ctx.Response.ContentLength64 = chunkSize;
                await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(0, chunkSize)).ConfigureAwait(false);
                return;
            }

            if (range == $"bytes={chunkSize}-{(chunkSize * 2) - 1}")
            {
                Interlocked.Increment(ref chunk1Hits);
                ctx.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                ctx.Response.Headers["Content-Range"] = $"bytes {chunkSize}-{(chunkSize * 2) - 1}/{payload.Length}";
                ctx.Response.ContentLength64 = chunkSize;
                // Send 4096 bytes immediately then stall mid-body past ChunkAttemptTimeout.
                await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(chunkSize, 4096)).ConfigureAwait(false);
                await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                await Task.WhenAny(chunk1RetryArrived.Task, Task.Delay(2000)).ConfigureAwait(false);
                return;
            }

            if (range == $"bytes={chunkSize + 4096}-{(chunkSize * 2) - 1}")
            {
                Interlocked.Increment(ref chunk1Hits);
                chunk1RetryArrived.TrySetResult();
                int len = chunkSize - 4096;
                ctx.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                ctx.Response.Headers["Accept-Ranges"] = "bytes";
                ctx.Response.Headers["Content-Range"] = $"bytes {chunkSize + 4096}-{(chunkSize * 2) - 1}/{payload.Length}";
                ctx.Response.ContentLength64 = len;
                await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(chunkSize + 4096, len)).ConfigureAwait(false);
                return;
            }

            ctx.Response.StatusCode = (int)HttpStatusCode.BadRequest;
        });

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir)
        {
            ChunkAttemptTimeout = TimeSpan.FromMilliseconds(150),
            ChunkRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        string destPath = Path.Combine(_gameDir, "stalled_chunked.bin");
        await installer.DownloadFileWithResumeAsync(
            [server.BaseUri.ToString()],
            "files/stalled_chunked.bin",
            destPath,
            payload.Length,
            expectedFileMd5,
            chunkInfos,
            nint.Zero,
            null,
            CancellationToken.None);

        Assert.Equal(2, chunk0Hits);
        Assert.Equal(2, chunk1Hits);
        Assert.Equal(payload, File.ReadAllBytes(destPath));
        Assert.False(File.Exists(destPath + ".pgrdl"));
    }

    [Fact]
    public async Task DownloadFileWithResume_ChunkedCorruptPartialThenRangeNotSupported200Ok_ResetsPartialAndSucceeds()
    {
        await using var server = new MockKuroServer();
        const int chunkSize = 16 * 1024;
        byte[] payload = CreateDeterministicBytes(chunkSize * 3, 113);
        string expectedFileMd5 = Md5Hex(payload);

        var chunkInfos = new KuroChunkInfo[]
        {
            new() { Start = 0, End = chunkSize - 1, Md5 = null },
            new() { Start = chunkSize, End = (chunkSize * 2) - 1, Md5 = null },
            new() { Start = chunkSize * 2, End = (chunkSize * 3) - 1, Md5 = null }
        };

        string destPath = Path.Combine(_gameDir, "corrupt_partial_200.bin");
        string partPath = destPath + ".pgrdl";
        byte[] corruptChunk0 = new byte[chunkSize];
        Array.Fill(corruptChunk0, (byte)0xFF);
        File.WriteAllBytes(partPath, corruptChunk0);

        int requestNum = 0;
        string? wholeFileRangeHeader = "uninitialized";
        long partialLengthAtWholeFileRequest = -1;

        server.MapHandler("/files/corrupt_partial_200.bin", async ctx =>
        {
            int num = Interlocked.Increment(ref requestNum);
            if (num >= 2)
            {
                wholeFileRangeHeader = ctx.Request.Headers["Range"];
                partialLengthAtWholeFileRequest = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            }

            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.ContentLength64 = payload.Length;
            await ctx.Response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
        });

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir)
        {
            ChunkAttemptTimeout = TimeSpan.FromMilliseconds(150),
            ChunkRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        long aggregateTracked = corruptChunk0.Length;
        await installer.DownloadFileWithResumeAsync(
            [server.BaseUri.ToString()],
            "files/corrupt_partial_200.bin",
            destPath,
            payload.Length,
            expectedFileMd5,
            chunkInfos,
            nint.Zero,
            delta => Interlocked.Add(ref aggregateTracked, delta),
            CancellationToken.None);

        Assert.Equal(2, requestNum);
        Assert.Null(wholeFileRangeHeader);
        Assert.Equal(0, partialLengthAtWholeFileRequest);
        byte[] actual = File.ReadAllBytes(destPath);
        Assert.Equal(payload, actual);
        Assert.Equal(expectedFileMd5, Md5Hex(actual));
        Assert.Equal(payload.Length, aggregateTracked);
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task DownloadFileWithResume_Chunked404_FailsOverImmediatelyWithoutRetrying()
    {
        await using var serverBadCdn = new MockKuroServer();
        await using var serverGoodCdn = new MockKuroServer();

        const int chunkSize = 16 * 1024;
        byte[] payload = CreateDeterministicBytes(chunkSize * 3, 127);
        string expectedFileMd5 = Md5Hex(payload);

        var chunkInfos = new KuroChunkInfo[]
        {
            new() { Start = 0, End = chunkSize - 1, Md5 = Md5Hex(payload[..chunkSize]) },
            new() { Start = chunkSize, End = (chunkSize * 2) - 1, Md5 = Md5Hex(payload[chunkSize..(chunkSize * 2)]) },
            new() { Start = chunkSize * 2, End = (chunkSize * 3) - 1, Md5 = Md5Hex(payload[(chunkSize * 2)..]) }
        };

        serverBadCdn.MapStatus("/files/chunked404.bin", (int)HttpStatusCode.NotFound);
        serverGoodCdn.MapBytes("/files/chunked404.bin", payload);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(serverGoodCdn.BaseUri.ToString()), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir)
        {
            ChunkAttemptTimeout = TimeSpan.FromMilliseconds(150),
            ChunkRetryDelay = TimeSpan.FromMilliseconds(10)
        };

        string destPath = Path.Combine(_gameDir, "chunked404.bin");
        await installer.DownloadFileWithResumeAsync(
            [serverBadCdn.BaseUri.ToString(), serverGoodCdn.BaseUri.ToString()],
            "files/chunked404.bin",
            destPath,
            payload.Length,
            expectedFileMd5,
            chunkInfos,
            nint.Zero,
            null,
            CancellationToken.None);

        Assert.Equal(1, serverBadCdn.GetRequestCount("/files/chunked404.bin"));
        Assert.Equal(3, serverGoodCdn.GetRequestCount("/files/chunked404.bin"));
        Assert.Equal(payload, File.ReadAllBytes(destPath));
        Assert.False(File.Exists(destPath + ".pgrdl"));
    }

    [Fact]
    public async Task DownloadFileWithResume_InvalidContentRangeAndUriReEncodeFallback_RecoverCleanly()
    {
        byte[] payload = CreateDeterministicBytes(20 * 1024, 91);
        string expectedMd5 = Md5Hex(payload);

        int rawPlusHits = 0;
        int escapedPlusHits = 0;
        using var handler = new DelegatingMockHandler(request =>
        {
            string escapedUri = request.RequestUri!.AbsoluteUri;
            if (escapedUri.StartsWith("https://bad-range.example.invalid/", StringComparison.Ordinal))
            {
                var badResp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[4096..])
                };
                badResp.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes 4096-{payload.Length - 1}/{payload.Length + 999}");
                return Task.FromResult(badResp);
            }

            if (escapedUri.Contains("part%201+name.bin", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref rawPlusHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (escapedUri.Contains("part%201%2Bname.bin", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref escapedPlusHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler);
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://bad-range.example.invalid/"), store, http);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        string destPath = Path.Combine(_gameDir, "part 1+name.bin");
        File.WriteAllBytes(destPath + ".pgrdl", payload[..4096]);

        await installer.DownloadFileWithResumeAsync(
            ["https://bad-range.example.invalid/", "https://cdn-special.example.invalid/"],
            "files/part 1+name.bin",
            destPath,
            payload.Length,
            expectedMd5,
            null,
            nint.Zero,
            null,
            CancellationToken.None);

        Assert.Equal(1, rawPlusHits);
        Assert.Equal(1, escapedPlusHits);
        Assert.Equal(payload, File.ReadAllBytes(destPath));
    }

    [Fact]
    public async Task StartInstall_ParallelDownloadsAndRetryPassOnTransientFailure_Succeed()
    {
        byte[] fileA = CreateDeterministicBytes(16 * 1024, 1);
        byte[] fileB = CreateDeterministicBytes(16 * 1024, 2);
        byte[] fileC = CreateDeterministicBytes(16 * 1024, 3);
        byte[] fileD = CreateDeterministicBytes(16 * 1024, 4);

        const string indexUrl = "https://cdn.example.invalid/launcher/game/G143/50015_TestToken123/index.json";
        string indexJson = """
            {
              "default": {
                "cdnList": [
                  { "url": "https://cdn.example.invalid/", "P": 1000, "K1": 1, "K2": 1 }
                ],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/",
                "config": { "version": "4.9.0" }
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(fileA)}}", "size": {{fileA.Length}} },
                { "dest": "PGR_Data/b.bin", "md5": "{{Md5Hex(fileB)}}", "size": {{fileB.Length}} },
                { "dest": "PGR_Data/c.bin", "md5": "{{Md5Hex(fileC)}}", "size": {{fileC.Length}} },
                { "dest": "PGR_Data/d.bin", "md5": "{{Md5Hex(fileD)}}", "size": {{fileD.Length}} }
              ]
            }
            """;

        int fileCHits = 0;
        int activeFileRequests = 0;
        int maxObservedConcurrency = 0;
        var twoConcurrentReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var handler = new DelegatingMockHandler(async request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == indexUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexJson, Encoding.UTF8, "application/json")
                };
            }

            if (url.EndsWith("/resource.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourceJson, Encoding.UTF8, "application/json")
                };
            }

            int current = Interlocked.Increment(ref activeFileRequests);
            try
            {
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxObservedConcurrency);
                    if (current <= prevMax)
                    {
                        break;
                    }
                }
                while (Interlocked.CompareExchange(ref maxObservedConcurrency, current, prevMax) != prevMax);

                if (Environment.ProcessorCount > 1 && !url.EndsWith("/c.bin", StringComparison.Ordinal))
                {
                    if (current >= 2)
                    {
                        twoConcurrentReached.TrySetResult();
                    }
                    else
                    {
                        await Task.WhenAny(twoConcurrentReached.Task, Task.Delay(500)).ConfigureAwait(false);
                    }
                }

                if (url.EndsWith("/PGR.exe", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileA) };
                }

                if (url.EndsWith("/b.bin", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileB) };
                }

                if (url.EndsWith("/c.bin", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref fileCHits) == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileC) };
                }

                if (url.EndsWith("/d.bin", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileD) };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            finally
            {
                Interlocked.Decrement(ref activeFileRequests);
            }
        });

        using var http = new HttpClient(handler);
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://cdn.example.invalid/"), store, http);
        gm.SetGamePath(_gameDir);
        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        var progressSnapshots = new List<InstallProgress>();
        await installer.StartInstallInternalAsync(
            (in InstallProgress p) => progressSnapshots.Add(p),
            null,
            CancellationToken.None);

        if (Environment.ProcessorCount > 1)
        {
            Assert.True(maxObservedConcurrency >= 2, $"Expected parallel downloads (>=2), observed {maxObservedConcurrency}.");
        }

        Assert.Equal(2, fileCHits);
        Assert.Equal(fileA, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(fileB, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "b.bin")));
        Assert.Equal(fileC, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "c.bin")));
        Assert.Equal(fileD, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "d.bin")));

        InstallProgress final = progressSnapshots[^1];
        long expectedTotal = fileA.Length + fileB.Length + fileC.Length + fileD.Length;
        Assert.Equal(expectedTotal, final.TotalBytesToDownload);
        Assert.Equal(expectedTotal, final.DownloadedBytes);
        Assert.Equal(4, final.DownloadedCount);
        Assert.Equal(4, final.TotalCountToDownload);
    }

    [Fact]
    public async Task PartialFreshInstall_DoesNotReportInstalledUntilCompleted_AndResumesCleanly()
    {
        byte[] exeBytes = CreateDeterministicBytes(12 * 1024, 11);
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.9.1}");
        byte[] largeAsset = CreateDeterministicBytes(32 * 1024, 22);

        const string indexUrl = "https://cdn.example.invalid/launcher/game/G143/50015_TestToken123/index.json";
        string indexJson = """
            {
              "default": {
                "cdnList": [{ "url": "https://cdn.example.invalid/", "P": 1000, "K1": 1, "K2": 1 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/",
                "config": { "version": "4.9.0" }
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(exeBytes)}}", "size": {{exeBytes.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} },
                { "dest": "PGR_Data/large.pak", "md5": "{{Md5Hex(largeAsset)}}", "size": {{largeAsset.Length}} }
              ]
            }
            """;

        using var cts = new CancellationTokenSource();
        int exeRequests = 0;
        int versionRequests = 0;
        var smallFilesDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int smallCompleted = 0;

        using var handler = new DelegatingMockHandler(async request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == indexUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexJson, Encoding.UTF8, "application/json")
                };
            }

            if (url.EndsWith("/resource.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(resourceJson, Encoding.UTF8, "application/json")
                };
            }

            if (url.EndsWith("/PGR.exe", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref exeRequests);
                if (Interlocked.Increment(ref smallCompleted) >= 2)
                {
                    smallFilesDone.TrySetResult();
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(exeBytes) };
            }

            if (url.EndsWith("/version.json", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref versionRequests);
                if (Interlocked.Increment(ref smallCompleted) >= 2)
                {
                    smallFilesDone.TrySetResult();
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(versionBytes) };
            }

            if (url.EndsWith("/large.pak", StringComparison.Ordinal))
            {
                if (!cts.IsCancellationRequested)
                {
                    await Task.WhenAny(smallFilesDone.Task, Task.Delay(500)).ConfigureAwait(false);
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(largeAsset) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var store = new PgrPluginSettingsStore(_settingsDir);

        // Pass 1: PGR.exe + version.json complete, large.pak cancels before finishing.
        using (var gm1 = new PgrGameManager(CreateMockRegion("https://cdn.example.invalid/"), store, http))
        using (var installer1 = new PgrGameInstaller(gm1, http, _cacheDir))
        {
            gm1.SetGamePath(_gameDir);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                installer1.StartInstallInternalAsync(null, null, cts.Token));
        }

        // Simulate Collapse restart / reload on the partial directory: PGR.exe + PGR_Data + version.json exist on disk,
        // yet IsGameInstalled MUST remain false because install did not finish.
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        using (var gmReloaded = new PgrGameManager(CreateMockRegion("https://cdn.example.invalid/"), store, http))
        using (var installerReloaded = new PgrGameInstaller(gmReloaded, http, _cacheDir))
        {
            gmReloaded.SetGamePath(_gameDir);
            gmReloaded.LoadConfig();

            gmReloaded.IsGameInstalled(out bool isInstalledPartial);
            gmReloaded.GetCurrentGameVersion(out GameVersion partialVersion);
            Assert.False(isInstalledPartial);
            Assert.Equal(GameVersion.Empty, partialVersion);
            Assert.False(PgrGameManager.IsValidInstallDirectory(_gameDir));

            // Remembered downloaded size reflects the completed files on disk.
            long alreadyDownloaded = await installerReloaded.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Install, CancellationToken.None);
            Assert.Equal(exeBytes.Length + versionBytes.Length, alreadyDownloaded);

            // Pass 2: resume finishes without re-downloading PGR.exe or version.json.
            await installerReloaded.StartInstallInternalAsync(null, null, CancellationToken.None);

            gmReloaded.IsGameInstalled(out bool isInstalledAfterComplete);
            gmReloaded.GetCurrentGameVersion(out GameVersion finalVersion);
            Assert.True(isInstalledAfterComplete);
            Assert.Equal(new GameVersion("4.9.1"), finalVersion);
            Assert.Equal(1, exeRequests);
            Assert.Equal(1, versionRequests);
            Assert.Equal(largeAsset, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "large.pak")));
        }
    }

    [Fact]
    public void IsIncompleteInstallDirectory_DetectsPartialMarkerDownloadingStateAndRootPartials()
    {
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), [0x4D, 0x5A]);
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), "{package_version:4.9.1}", Encoding.UTF8);

        Assert.False(PgrGameManager.IsIncompleteInstallDirectory(_gameDir));

        // Legacy partial install (has .pgrdl outside staging/patch temp and no finished launcherDownloadConfig.json)
        string partialFile = Path.Combine(_gameDir, "PGR_Data", "chunk.pgrdl");
        File.WriteAllBytes(partialFile, [1, 2, 3]);
        Assert.True(PgrGameManager.IsIncompleteInstallDirectory(_gameDir));
        File.Delete(partialFile);

        // Explicit downloading state in launcherDownloadConfig.json
        string dlConfig = Path.Combine(_gameDir, "launcherDownloadConfig.json");
        File.WriteAllText(dlConfig, """{"version":"4.9.1","reUseVersion":"","state":"downloading","isPreDownload":false}""", Encoding.UTF8);
        Assert.True(PgrGameManager.IsIncompleteInstallDirectory(_gameDir));

        // Completed launcherDownloadConfig.json -> valid install
        File.WriteAllText(dlConfig, """{"version":"4.9.1","reUseVersion":"4.9.1","state":"finish","isPreDownload":false}""", Encoding.UTF8);
        Assert.False(PgrGameManager.IsIncompleteInstallDirectory(_gameDir));
    }

    [Fact]
    public void IsInstalled_DoesNotRecursivelyScanPgrdlOnPropertyRead_WhileLoadConfigDetectsLegacyAndMarkersActImmediately()
    {
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), [0x4D, 0x5A]);
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), "{package_version:4.9.1}", Encoding.UTF8);

        using var http = new HttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://cdn.example.invalid/"), store, http);

        gm.SetGamePath(_gameDir);
        gm.LoadConfig();

        gm.IsGameInstalled(out bool initialInstalled);
        Assert.True(initialInstalled);

        string latePartial = Path.Combine(_gameDir, "PGR_Data", "late.pgrdl");
        File.WriteAllBytes(latePartial, [1, 2, 3]);

        gm.IsGameInstalled(out bool installedWithLatePartialBeforeLoadConfig);
        Assert.True(installedWithLatePartialBeforeLoadConfig);

        gm.LoadConfig();
        gm.IsGameInstalled(out bool installedAfterLoadConfig);
        gm.GetCurrentGameVersion(out GameVersion versionAfterLoadConfig);
        Assert.False(installedAfterLoadConfig);
        Assert.Equal(GameVersion.Empty, versionAfterLoadConfig);

        File.Delete(latePartial);
        gm.LoadConfig();
        gm.IsGameInstalled(out bool installedAfterDeleteAndLoadConfig);
        Assert.True(installedAfterDeleteAndLoadConfig);

        string installingMarker = Path.Combine(_gameDir, PgrGameManager.InstallingMarkerFileName);
        File.WriteAllBytes(installingMarker, []);
        gm.IsGameInstalled(out bool installedWithMarker);
        Assert.False(installedWithMarker);

        File.Delete(installingMarker);
        File.WriteAllText(
            Path.Combine(_gameDir, "launcherDownloadConfig.json"),
            """{"version":"4.9.1","reUseVersion":"","state":"downloading","isPreDownload":false}""",
            Encoding.UTF8);
        gm.IsGameInstalled(out bool installedWithDownloadingConfig);
        Assert.False(installedWithDownloadingConfig);
    }

    private sealed class DelegatingMockHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return responder(request);
        }
    }

    private sealed class PartialFailStream(byte[] prefix) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= prefix.Length)
            {
                throw new IOException("Simulated mid-stream disconnect");
            }

            int toCopy = Math.Min(count, prefix.Length - _offset);
            Buffer.BlockCopy(prefix, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static unsafe void RegisterTestCallbacks()
    {
        nint regThrottlePtr = GetRequiredExportPointer("RegisterSpeedThrottlerService");
        nint setPerFilePtr = GetRequiredExportPointer("SetPerFileProgressCallback");

        var registerThrottle = (delegate* unmanaged[Cdecl]<nint, nint, int>)regThrottlePtr;
        var setPerFileProgress = (delegate* unmanaged[Cdecl]<nint, int>)setPerFilePtr;

        nint addBytesFn = (nint)(delegate* unmanaged[Cdecl]<nint, long, nint, nint*, int>)&OnAddBytesOrWait;
        nint getSharedFn = (nint)(delegate* unmanaged[Cdecl]<long*, long*, void>)&OnGetSharedThrottleBytes;
        nint perFileFn = (nint)(delegate* unmanaged[Cdecl]<InstallPerFileProgress*, void>)&OnPerFileProgress;

        Assert.Equal(0, registerThrottle(addBytesFn, getSharedFn));
        Assert.Equal(0, setPerFileProgress(perFileFn));
    }

    private static unsafe void UnregisterTestCallbacks()
    {
        nint regThrottlePtr = GetRequiredExportPointer("RegisterSpeedThrottlerService");
        nint setPerFilePtr = GetRequiredExportPointer("SetPerFileProgressCallback");

        var registerThrottle = (delegate* unmanaged[Cdecl]<nint, nint, int>)regThrottlePtr;
        var setPerFileProgress = (delegate* unmanaged[Cdecl]<nint, int>)setPerFilePtr;

        registerThrottle(nint.Zero, nint.Zero);
        setPerFileProgress(nint.Zero);
    }

    private static unsafe nint GetRequiredExportPointer(string name)
    {
        fixed (char* pName = name)
        {
            void* fnPtr = null;
            int hr = SharedStatic.TryGetApiExportPointer(pName, &fnPtr);
            Assert.Equal(0, hr);
            Assert.True(fnPtr != null, $"Export '{name}' returned null pointer.");
            return (nint)fnPtr;
        }
    }

    private static long _throttledBytesTotal;
    private static int _throttleCallCount;
    private static nint _activeThrottleContext;
    private static readonly ConcurrentQueue<(long Downloaded, long Total)> _perFileEvents = new();

    private static void ResetCallbackCounters()
    {
        Volatile.Write(ref _activeThrottleContext, nint.Zero);
        Interlocked.Exchange(ref _throttledBytesTotal, 0);
        Interlocked.Exchange(ref _throttleCallCount, 0);
        while (_perFileEvents.TryDequeue(out _))
        {
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateEventW(
        nint lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        nint lpName);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnAddBytesOrWait(nint context, long readBytes, nint zero, nint* completionHandle)
    {
        if (context == Volatile.Read(ref _activeThrottleContext))
        {
            Interlocked.Add(ref _throttledBytesTotal, readBytes);
            Interlocked.Increment(ref _throttleCallCount);
        }

        *completionHandle = CreateEventW(nint.Zero, true, true, nint.Zero);
        return *completionHandle == nint.Zero ? Marshal.GetHRForLastWin32Error() : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnGetSharedThrottleBytes(long* bytesPerSecond, long* burstBytes)
    {
        *bytesPerSecond = 0;
        *burstBytes = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnPerFileProgress(InstallPerFileProgress* progress)
    {
        if (progress != null)
        {
            _perFileEvents.Enqueue((progress->PerFileDownloadedBytes, progress->PerFileTotalBytes));
        }
    }

    private sealed class TestExports : SharedStaticV1Ext<TestExports>
    {
        static TestExports()
        {
            Load<TestPlugin>(new GameVersion(0, 1, 0, 0));
        }

        public static void EnsureInitialized()
        {
        }
    }

    [GeneratedComClass]
    private sealed partial class TestPlugin : PluginBase
    {
        private static readonly DateTime CreationDate = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);

        public override void GetPluginName(out string result) => result = "TestPlugin";
        public override void GetPluginDescription(out string result) => result = "Test";
        public override void GetPluginAuthor(out string result) => result = "Test";

        public override unsafe void GetPluginCreationDate(out DateTime* result)
        {
            fixed (DateTime* p = &CreationDate)
            {
                result = p;
            }
        }

        public override void GetPresetConfigCount(out int count) => count = 0;

        public override void GetPresetConfig(int index, out IPluginPresetConfig result) =>
            throw new ArgumentOutOfRangeException(nameof(index));
    }
}
