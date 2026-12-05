using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.PGR.Management;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Tests.Infrastructure;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

[Collection("PluginInstallerStaticCallbacks")]
public sealed class VerifyHashCacheAndSafetyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsDir;
    private readonly string _cacheDir;
    private readonly string _gameDir;
    private readonly string _userSaveDir;

    public VerifyHashCacheAndSafetyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-verify-tests-{Guid.NewGuid():N}");
        _settingsDir = Path.Combine(_tempDir, "settings");
        _cacheDir = Path.Combine(_tempDir, "cache");
        _gameDir = Path.Combine(_tempDir, "game");
        _userSaveDir = Path.Combine(_tempDir, "LocalLow", "kurogame", "PGR");

        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_cacheDir);
        Directory.CreateDirectory(_gameDir);
        Directory.CreateDirectory(_userSaveDir);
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
            data[i] = (byte)((i * 17 + seed) & 0xFF);
        }

        return data;
    }

    [Fact]
    public async Task VerifyAndRepair_SecondPassHitsHashCache_AndModificationInvalidatesAndRepairs()
    {
        await using var server = new MockKuroServer();

        byte[] exeBytes = CreateDeterministicBytes(32 * 1024, 2);
        byte[] dataBytes = CreateDeterministicBytes(64 * 1024, 5);
        byte[] emptyBytes = [];

        string exeMd5 = Md5Hex(exeBytes);
        string dataMd5 = Md5Hex(dataBytes);
        string emptyMd5 = Md5Hex(emptyBytes);

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/"
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{exeMd5}}", "size": {{exeBytes.Length}} },
                { "dest": "PGR_Data/data.unity3d", "md5": "{{dataMd5}}", "size": {{dataBytes.Length}} },
                { "dest": "PGR_Data/empty.marker", "md5": "{{emptyMd5}}", "size": 0 }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/4.9.1/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR.exe", exeBytes);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR_Data/data.unity3d", dataBytes);

        // Seed valid installed files
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), exeBytes);
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        string dataPath = Path.Combine(_gameDir, "PGR_Data", "data.unity3d");
        File.WriteAllBytes(dataPath, dataBytes);
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR_Data", "empty.marker"), emptyBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        // First pass: computes disk MD5 for non-zero files, zero cache hits
        VerifyAndRepairResult pass1 = await installer.VerifyAndRepairAsync(null, null, repairCorrupted: true, CancellationToken.None);
        Assert.Equal(3, pass1.TotalFilesChecked);
        Assert.Equal(0, pass1.CacheHits);
        Assert.Equal(2, pass1.DiskHashesComputed);
        Assert.Equal(0, pass1.RepairedFiles);

        // Second pass with a fresh installer instance reading persisted cache: skips disk MD5 reads
        using var installer2 = new PgrGameInstaller(gm, http, _cacheDir);
        VerifyAndRepairResult pass2 = await installer2.VerifyAndRepairAsync(null, null, repairCorrupted: true, CancellationToken.None);
        Assert.Equal(3, pass2.TotalFilesChecked);
        Assert.Equal(2, pass2.CacheHits);
        Assert.Equal(0, pass2.DiskHashesComputed);
        Assert.Equal(0, pass2.RepairedFiles);

        // Corrupt data.unity3d (same length, different content + bumped mtime) -> invalidates cache and repairs
        byte[] corrupted = (byte[])dataBytes.Clone();
        corrupted[100] ^= 0xFF;
        File.WriteAllBytes(dataPath, corrupted);
        File.SetLastWriteTimeUtc(dataPath, DateTime.UtcNow.AddSeconds(5));

        VerifyAndRepairResult pass3 = await installer2.VerifyAndRepairAsync(null, null, repairCorrupted: true, CancellationToken.None);
        Assert.Equal(1, pass3.CacheHits); // PGR.exe stayed cached
        Assert.Equal(1, pass3.DiskHashesComputed); // data.unity3d was re-hashed due to mtime change
        Assert.Equal(1, pass3.MissingOrCorruptedFiles);
        Assert.Equal(1, pass3.RepairedFiles);
        Assert.Equal(dataBytes, File.ReadAllBytes(dataPath));
    }

    [Fact]
    public async Task VerifyAndRepair_RemovesStaleManifestTrackedFiles_AndLeavesUserDataUntouched()
    {
        await using var server = new MockKuroServer();

        byte[] exeBytes = CreateDeterministicBytes(8192, 3);
        byte[] staleBytes = CreateDeterministicBytes(4096, 9);
        string exeMd5 = Md5Hex(exeBytes);
        string staleMd5 = Md5Hex(staleBytes);

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/"
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{exeMd5}}", "size": {{exeBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/4.9.1/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR.exe", exeBytes);

        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), exeBytes);
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        string stalePath = Path.Combine(_gameDir, "PGR_Data", "obsolete.ab");
        File.WriteAllBytes(stalePath, staleBytes);

        // Simulated %LOCALAPPDATA%Low\kurogame\PGR user data AND an unrelated user file inside installDir
        string saveFile = Path.Combine(_userSaveDir, "LocalSettings.json");
        File.WriteAllText(saveFile, "{\"volume\":80}");
        string userScreenshot = Path.Combine(_gameDir, "Screenshots", "memory.png");
        Directory.CreateDirectory(Path.GetDirectoryName(userScreenshot)!);
        File.WriteAllBytes(userScreenshot, [1, 2, 3, 4]);

        // Seed hash cache tracking the old obsolete.ab from a prior version
        var staleInfo = new FileInfo(stalePath);
        var cache = new PgrFileHashCache("PgrTest", _cacheDir);
        cache.SetVerifiedMd5("PGR_Data/obsolete.ab", staleInfo.Length, staleInfo.LastWriteTimeUtc.Ticks, staleMd5);
        cache.Save();

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        VerifyAndRepairResult result = await installer.VerifyAndRepairAsync(null, null, repairCorrupted: true, CancellationToken.None);

        Assert.Equal(1, result.RemovedStaleFiles);
        Assert.False(File.Exists(stalePath));
        Assert.True(File.Exists(saveFile));
        Assert.True(File.Exists(userScreenshot));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("C:\\evil.txt")]
    [InlineData("\\\\server\\share\\evil.dll")]
    public async Task InstallAndVerify_AdversarialManifestPaths_ThrowInvalidDataExceptionBeforeCreatingAnyFile(string evilDest)
    {
        await using var server = new MockKuroServer();

        byte[] goodBytes = Encoding.UTF8.GetBytes("ok");
        string goodMd5 = Md5Hex(goodBytes);

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/"
              }
            }
            """;

        string escapedEvilDest = evilDest.Replace("\\", "\\\\");
        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{goodMd5}}", "size": {{goodBytes.Length}} },
                { "dest": "{{escapedEvilDest}}", "md5": "{{goodMd5}}", "size": {{goodBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/4.9.1/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR.exe", goodBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.StartInstallInternalAsync(null, null, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_gameDir, "PGR.exe")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "escape.txt")));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.VerifyAndRepairAsync(null, null, repairCorrupted: true, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_gameDir, "PGR.exe")));
    }

    [Theory]
    [InlineData("{ truncated")]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"entries\": 123}")]
    public void PgrFileHashCache_CorruptJson_RecoversCleanlyToEmptyCache(string corruptJson)
    {
        string cacheFile = Path.Combine(_cacheDir, "hash-cache-PgrTest.json");
        File.WriteAllText(cacheFile, corruptJson);

        var cache = new PgrFileHashCache("PgrTest", _cacheDir);
        cache.Load();

        Assert.Empty(cache.GetAllTrackedKeys());
        Assert.False(cache.TryGetVerifiedMd5("PGR.exe", 10, 100, out _));

        // Ensure subsequent Set + Save works cleanly
        cache.SetVerifiedMd5("PGR.exe", 10, 100, "abcdef");
        cache.Save();

        var reloaded = new PgrFileHashCache("PgrTest", _cacheDir);
        reloaded.Load();
        Assert.True(reloaded.TryGetVerifiedMd5("PGR.exe", 10, 100, out string md5));
        Assert.Equal("abcdef", md5);
    }

    [Fact]
    public async Task UninstallAsyncInner_RemovesKnownGameFilesAndLeavesUserSavesUntouched()
    {
        // Populate PGR game layout files and directories
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(_gameDir, "baselib.dll"), [1, 2]);
        File.WriteAllBytes(Path.Combine(_gameDir, "GameAssembly.dll"), [3, 4]);
        File.WriteAllBytes(Path.Combine(_gameDir, "PGRBase.dll"), [5, 6]);
        File.WriteAllBytes(Path.Combine(_gameDir, "UnityPlayer.dll"), [7, 8]);
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), "{package_version:4.9.1}");
        File.WriteAllText(Path.Combine(_gameDir, "launcherDownloadConfig.json"), "{\"version\":\"4.9.1\"}");
        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data", "StreamingAssets"));
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR_Data", "StreamingAssets", "bundle.ab"), [9, 10]);
        Directory.CreateDirectory(Path.Combine(_gameDir, "AntiCheatExpert"));
        File.WriteAllBytes(Path.Combine(_gameDir, "AntiCheatExpert", "ace.dat"), [11]);
        Directory.CreateDirectory(Path.Combine(_gameDir, ".pgr_predownload", "4.10.0"));
        File.WriteAllBytes(Path.Combine(_gameDir, ".pgr_predownload", "4.10.0", "patch.krpdiff"), [12]);

        // Unrelated user files inside installDir and simulated %LOCALAPPDATA%Low\kurogame\PGR\
        string userNotes = Path.Combine(_gameDir, "my-notes.txt");
        File.WriteAllText(userNotes, "keep me");
        string localLowSave = Path.Combine(_userSaveDir, "UserData.db");
        File.WriteAllText(localLowSave, "precious save");

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion("https://example.invalid"), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.UninstallInternalAsync(CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_gameDir, "PGR.exe")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "baselib.dll")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "GameAssembly.dll")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "PGRBase.dll")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "UnityPlayer.dll")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "version.json")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "launcherDownloadConfig.json")));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, "PGR_Data")));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, "AntiCheatExpert")));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, ".pgr_predownload")));

        Assert.True(File.Exists(userNotes));
        Assert.True(File.Exists(localLowSave));

        gm.IsGameInstalled(out bool installed);
        Assert.False(installed);
    }

    [Fact]
    public async Task VerifyAndRepair_WithPreExistingPgrdlPartials_ReportsExactTotalRepairProgress()
    {
        await using var server = new MockKuroServer();

        byte[] partialResumedBytes = CreateDeterministicBytes(32 * 1024, 11);
        byte[] completeValidBytes = CreateDeterministicBytes(24 * 1024, 22);
        byte[] completeCorruptBytes = CreateDeterministicBytes(16 * 1024, 33);

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.1/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.1/resources/"
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(partialResumedBytes)}}", "size": {{partialResumedBytes.Length}} },
                { "dest": "PGR_Data/complete.bin", "md5": "{{Md5Hex(completeValidBytes)}}", "size": {{completeValidBytes.Length}} },
                { "dest": "PGR_Data/corrupt_part.bin", "md5": "{{Md5Hex(completeCorruptBytes)}}", "size": {{completeCorruptBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/4.9.1/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR.exe", partialResumedBytes);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR_Data/complete.bin", completeValidBytes);
        server.MapBytes("/launcher/game/G143/4.9.1/resources/PGR_Data/corrupt_part.bin", completeCorruptBytes);

        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));

        // 1) Partial .pgrdl (12 KiB of 32 KiB) for missing PGR.exe
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR.exe.pgrdl"), partialResumedBytes[..12288]);
        // 2) Already-complete valid .pgrdl (24 KiB of 24 KiB) for missing complete.bin
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR_Data", "complete.bin.pgrdl"), completeValidBytes);
        // 3) Already-complete corrupt .pgrdl (16 KiB of 16 KiB with bad content) for missing corrupt_part.bin
        byte[] badPartial = (byte[])completeCorruptBytes.Clone();
        badPartial[0] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(_gameDir, "PGR_Data", "corrupt_part.bin.pgrdl"), badPartial);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        var downloadPhaseProgress = new List<InstallProgress>();
        InstallProgressState currentState = InstallProgressState.Idle;

        VerifyAndRepairResult result = await installer.VerifyAndRepairAsync(
            (in InstallProgress p) =>
            {
                if (currentState == InstallProgressState.Download)
                {
                    downloadPhaseProgress.Add(p);
                }
            },
            state => currentState = state,
            repairCorrupted: true,
            CancellationToken.None);

        long expectedTotal = partialResumedBytes.Length + completeValidBytes.Length + completeCorruptBytes.Length;
        Assert.Equal(3, result.MissingOrCorruptedFiles);
        Assert.Equal(3, result.RepairedFiles);
        Assert.NotEmpty(downloadPhaseProgress);

        InstallProgress finalDownloadProgress = downloadPhaseProgress[^1];
        Assert.Equal(expectedTotal, finalDownloadProgress.TotalBytesToDownload);
        Assert.Equal(expectedTotal, finalDownloadProgress.DownloadedBytes);
        Assert.Equal(3, finalDownloadProgress.DownloadedCount);
        Assert.Equal(3, finalDownloadProgress.TotalCountToDownload);

        Assert.Equal(partialResumedBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(completeValidBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "complete.bin")));
        Assert.Equal(completeCorruptBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "corrupt_part.bin")));
        Assert.Equal(0, server.GetRequestCount("/launcher/game/G143/4.9.1/resources/PGR_Data/complete.bin"));
    }
}
