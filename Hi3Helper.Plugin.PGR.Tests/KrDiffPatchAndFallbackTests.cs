using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.PGR.Management;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Tests.Infrastructure;
using Hi3Helper.Plugin.PGR.Utils;
using SharpHPatchZ;
using SharpHPatchZ.Header;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

[Collection("PluginInstallerStaticCallbacks")]
public sealed class KrDiffPatchAndFallbackTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsDir;
    private readonly string _cacheDir;
    private readonly string _gameDir;

    public KrDiffPatchAndFallbackTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-patch-tests-{Guid.NewGuid():N}");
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
            ProfileName: "PgrPatchTest",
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
            data[i] = (byte)((i * 29 + seed) & 0xFF);
        }

        return data;
    }

    private static byte[] CreateZipArchiveBytes(params (string EntryName, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entryName, byte[] content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(entryName);
                using Stream entryStream = entry.Open();
                entryStream.Write(content, 0, content.Length);
            }
        }

        return ms.ToArray();
    }

    private void SeedInstalledGame(string version, Dictionary<string, byte[]> files)
    {
        foreach ((string relPath, byte[] bytes) in files)
        {
            string fullPath = Path.Combine(_gameDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, bytes);
        }

        Directory.CreateDirectory(Path.Combine(_gameDir, "PGR_Data"));
        File.WriteAllText(
            Path.Combine(_gameDir, "launcherDownloadConfig.json"),
            $$"""{"version":"{{version}}","reUseVersion":"{{version}}","state":"finish","isPreDownload":false,"appId":"50015"}""");
        File.WriteAllText(Path.Combine(_gameDir, "version.json"), $$"""{package_version:{{version}}}""");
    }

    [Fact]
    public void HPatchZNative_SingleFileAndKuroDirZstdPatches_ApplyCleanlyWithBoundedStreams()
    {
        string workDir = Path.Combine(_tempDir, "hpatch-unit");
        Directory.CreateDirectory(workDir);

        byte[] oldSingle = CreateDeterministicBytes(8192, 3);
        byte[] newSingle = new byte[12288];
        Array.Copy(oldSingle, 0, newSingle, 0, 2048);
        CreateDeterministicBytes(10240, 9).CopyTo(newSingle.AsSpan(2048));

        string oldSinglePath = Path.Combine(workDir, "old.bin");
        string diffSinglePath = Path.Combine(workDir, "single.krdiff");
        string outSinglePath = Path.Combine(workDir, "out.bin");
        File.WriteAllBytes(oldSinglePath, oldSingle);
        File.WriteAllBytes(diffSinglePath, SyntheticHdiffBuilder.BuildHdiff13Zstd(oldSingle, newSingle, copyLength: 2048));

        Assert.Equal(oldSingle.Length, HPatchZNative.GetExpectedOldSize(diffSinglePath));
        using (HDiffInfo info = HPatch.CreateInstance(diffSinglePath, new InitializeOptions()))
        {
            IReadOnlyList<HPatchZNative.PatchSectionStream> sections = HPatchZNative.CreateSectionStreams(info, diffSinglePath);
            Assert.Equal(4, sections.Count);
            foreach (HPatchZNative.PatchSectionStream section in sections)
            {
                section.Dispose();
            }
        }

        HPatchZNative.ApplyPatch(oldSinglePath, diffSinglePath, outSinglePath, CancellationToken.None);
        Assert.Equal(newSingle, File.ReadAllBytes(outSinglePath));

        // Kuro HDIFF19 directory patch with zstd
        string srcDir = Path.Combine(workDir, "src_dir");
        string dstDir = Path.Combine(workDir, "dst_dir");
        Directory.CreateDirectory(Path.Combine(srcDir, "PGR_Data"));
        byte[] oldDirFile = CreateDeterministicBytes(4096, 11);
        byte[] newDirFile = new byte[6144];
        Array.Copy(oldDirFile, 0, newDirFile, 0, 1024);
        CreateDeterministicBytes(5120, 44).CopyTo(newDirFile.AsSpan(1024));
        File.WriteAllBytes(Path.Combine(srcDir, "PGR_Data", "bundle.ab"), oldDirFile);

        string dirDiffPath = Path.Combine(workDir, "dir.krpdiff");
        File.WriteAllBytes(dirDiffPath, SyntheticHdiffBuilder.BuildKuroHdiff19DirZstd("PGR_Data/bundle.ab", oldDirFile, newDirFile, copyLength: 1024));

        Assert.Equal(oldDirFile.Length, HPatchZNative.GetExpectedOldSize(dirDiffPath));
        long reportedDeltaSum = 0;
        HPatchZNative.ApplyDirPatch(srcDir, dirDiffPath, dstDir, delta => Interlocked.Add(ref reportedDeltaSum, delta), CancellationToken.None);
        Assert.Equal(newDirFile, File.ReadAllBytes(Path.Combine(dstDir, "PGR_Data", "bundle.ab")));
        Assert.True(reportedDeltaSum >= newDirFile.Length);
    }

    [Fact]
    public async Task StartUpdate_ValidKrDiffKrzipAndDeleteFiles_TransformsFilesVerifiesMd5LeavesNoTempOrBackupAndUpdatesConfig()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(16 * 1024, 1);
        byte[] newExe = new byte[20 * 1024];
        Array.Copy(oldExe, 0, newExe, 0, 4096);
        CreateDeterministicBytes(16 * 1024, 2).CopyTo(newExe.AsSpan(4096));

        byte[] oldBundle = CreateDeterministicBytes(12 * 1024, 5);
        byte[] newBundle = new byte[14 * 1024];
        Array.Copy(oldBundle, 0, newBundle, 0, 2048);
        CreateDeterministicBytes(12 * 1024, 6).CopyTo(newBundle.AsSpan(2048));

        byte[] zipPluginBytes = Encoding.UTF8.GetBytes("krzip-extracted-dll-v2");
        byte[] directVersionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");
        byte[] obsoleteBytes = Encoding.UTF8.GetBytes("obsolete-from-4.9.0");

        byte[] singleDiffBytes = SyntheticHdiffBuilder.BuildHdiff13Zstd(oldExe, newExe, copyLength: 4096);
        byte[] dirDiffBytes = SyntheticHdiffBuilder.BuildKuroHdiff19DirZstd("PGR_Data/bundle.ab", oldBundle, newBundle, copyLength: 2048);
        byte[] krzipBytes = CreateZipArchiveBytes(("PGR_Data/Plugins/helper.dll", zipPluginBytes));

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe,
            ["PGR_Data/bundle.ab"] = oldBundle,
            ["PGR_Data/obsolete.dat"] = obsoleteBytes
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{singleDiffBytes.Length + dirDiffBytes.Length + krzipBytes.Length + directVersionBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(singleDiffBytes).ToUpperInvariant()}}", "size": {{singleDiffBytes.Length}} },
                { "dest": "bundle.krpdiff", "md5": "{{Md5Hex(dirDiffBytes)}}", "size": {{dirDiffBytes.Length}} },
                { "dest": "plugins.krzip", "md5": "{{Md5Hex(krzipBytes).ToUpperInvariant()}}", "size": {{krzipBytes.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(directVersionBytes).ToUpperInvariant()}}", "size": {{directVersionBytes.Length}}, "fromFolder": "launcher/game/G143/4.10.0/override/" }
              ],
              "deleteFiles": [
                { "dest": "PGR_Data/obsolete.dat" }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe).ToUpperInvariant()}}", "size": {{newExe.Length}} } ]
                },
                {
                  "dest": "bundle.krpdiff",
                  "srcFiles": [ { "dest": "PGR_Data/bundle.ab", "md5": "{{Md5Hex(oldBundle).ToUpperInvariant()}}", "size": {{oldBundle.Length}} } ],
                  "dstFiles": [ { "dest": "PGR_Data/bundle.ab", "md5": "{{Md5Hex(newBundle).ToUpperInvariant()}}", "size": {{newBundle.Length}} } ]
                }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", singleDiffBytes);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/bundle.krpdiff", dirDiffBytes);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/plugins.krzip", krzipBytes);
        server.MapBytes("/launcher/game/G143/4.10.0/override/version.json", directVersionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        var states = new List<InstallProgressState>();
        await installer.StartUpdateInternalAsync(null, s => states.Add(s), CancellationToken.None);

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(newBundle, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "bundle.ab")));
        Assert.Equal(zipPluginBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "Plugins", "helper.dll")));
        Assert.Equal(directVersionBytes, File.ReadAllBytes(Path.Combine(_gameDir, "version.json")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "PGR_Data", "obsolete.dat")));

        // Zero leftover temp/backup files
        Assert.False(Directory.Exists(Path.Combine(_gameDir, ".pgr_patch_tmp")));
        Assert.Empty(Directory.GetFiles(_gameDir, "*.pgrbak", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_gameDir, "*.pgrpatch.tmp", SearchOption.AllDirectories));

        // launcherDownloadConfig.json updated to 4.10.0
        KuroLauncherDownloadConfig? cfg = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(_gameDir, "launcherDownloadConfig.json")),
            PgrJsonContext.Default.KuroLauncherDownloadConfig);
        Assert.NotNull(cfg);
        Assert.Equal("4.10.0", cfg!.Version);
        Assert.Equal(InstallProgressState.Completed, states[^1]);
    }

    [Fact]
    public async Task StartUpdate_CorruptPatchPayload_LeavesOriginalUntouchedAndFallsBackToResourceJsonDownload()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(8192, 4);
        byte[] newExe = CreateDeterministicBytes(10240, 8);
        byte[] corruptDiff = Encoding.UTF8.GetBytes("NOT_A_VALID_HDIFF_PAYLOAD_CORRUPTED");
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{corruptDiff.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(corruptDiff)}}", "size": {{corruptDiff.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", corruptDiff);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/PGR.exe", newExe);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(1, server.GetRequestCount("/launcher/game/G143/4.10.0/resources/PGR.exe"));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, ".pgr_patch_tmp")));
        Assert.Empty(Directory.GetFiles(_gameDir, "*.pgrbak", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task StartUpdate_MissingPatchConfigFallsBackToFullSync_AndRejectsPathTraversalInDeleteFiles()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(4096, 1);
        byte[] newExe = CreateDeterministicBytes(6144, 7);
        byte[] staleBytes = Encoding.UTF8.GetBytes("stale-tracked");
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        SeedInstalledGame("4.8.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe,
            ["PGR_Data/stale.bin"] = staleBytes
        });

        var staleInfo = new FileInfo(Path.Combine(_gameDir, "PGR_Data", "stale.bin"));
        var cache = new PgrFileHashCache("PgrPatchTest", _cacheDir);
        cache.SetVerifiedMd5("PGR_Data/stale.bin", staleInfo.Length, staleInfo.LastWriteTimeUtc.Ticks, Md5Hex(staleBytes));
        cache.Save();

        // Only patchConfig for 4.9.0 exists; installed 4.8.0 has no transition
        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    { "version": "4.9.0", "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json", "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/" }
                  ]
                }
              }
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/PGR.exe", newExe);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "PGR_Data", "stale.bin")));

        // Now verify ../evil in deleteFiles[] is strictly rejected before touching disk
        string evilTargetOutside = Path.Combine(_tempDir, "evil.txt");
        File.WriteAllText(evilTargetOutside, "must-never-be-deleted");
        string safeFileInside = Path.Combine(_gameDir, "PGR_Data", "keep_until_validated.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(safeFileInside)!);
        File.WriteAllText(safeFileInside, "untouched");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });
        gm.InvalidateCache();
        gm.LoadConfig();

        string evilPatchIndexJson = """
            {
              "resource": [],
              "deleteFiles": [
                { "dest": "PGR_Data/keep_until_validated.dat" },
                { "dest": "../evil.txt" }
              ],
              "groupInfos": []
            }
            """;
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", evilPatchIndexJson);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.StartUpdateInternalAsync(null, null, CancellationToken.None));

        Assert.True(File.Exists(evilTargetOutside));
        Assert.True(File.Exists(safeFileInside));
    }

    [Fact]
    public async Task StartUpdate_AtomicSwapFailure_RestoresPgrbakToOriginalBeforeFallback()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(8192, 2);
        byte[] newExe = new byte[10240];
        Array.Copy(oldExe, 0, newExe, 0, 2048);
        CreateDeterministicBytes(8192, 12).CopyTo(newExe.AsSpan(2048));
        byte[] diffBytes = SyntheticHdiffBuilder.BuildHdiff13Zstd(oldExe, newExe, copyLength: 2048);
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        // Direct unit check on AtomicSwapBatchWithRollback first: verify .pgrbak restores original bytes
        string unitTmp = Path.Combine(_tempDir, "unit_staged.bin");
        string unitDst = Path.Combine(_tempDir, "unit_target.bin");
        File.WriteAllBytes(unitTmp, newExe);
        File.WriteAllBytes(unitDst, oldExe);

        Assert.Throws<IOException>(() =>
            PgrGameInstaller.AtomicSwapBatchWithRollback(
                [new PgrGameInstaller.SwapFileOperation(unitTmp, unitDst)],
                (staged, dst) =>
                {
                    Assert.True(File.Exists(dst + ".pgrbak"));
                    throw new IOException("Simulated swap move failure");
                }));

        Assert.Equal(oldExe, File.ReadAllBytes(unitDst));
        Assert.False(File.Exists(unitDst + ".pgrbak"));

        // Now full StartUpdateAsyncInner check: fail swap -> rollback restores original -> fallback downloads full file
        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{diffBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(diffBytes)}}", "size": {{diffBytes.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", diffBytes);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/PGR.exe", newExe);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        bool sawOriginalRestoredAfterRollback = false;
        using var installer = new PgrGameInstaller(gm, http, _cacheDir)
        {
            OnBeforeSwapDestinationMove = (_, dst) =>
            {
                if (Path.GetFileName(dst).Equals("PGR.exe", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True(File.Exists(dst + ".pgrbak"));
                    throw new IOException("Simulated swap failure on PGR.exe");
                }
            }
        };

        // Intercept fallback download request to confirm PGR.exe was already restored before fallback ran
        server.MapHandler("/launcher/game/G143/4.10.0/resources/PGR.exe", async ctx =>
        {
            string liveExePath = Path.Combine(_gameDir, "PGR.exe");
            sawOriginalRestoredAfterRollback = File.Exists(liveExePath) &&
                                               !File.Exists(liveExePath + ".pgrbak") &&
                                               File.ReadAllBytes(liveExePath).AsSpan().SequenceEqual(oldExe);

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = newExe.Length;
            await ctx.Response.OutputStream.WriteAsync(newExe).ConfigureAwait(false);
        });

        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.True(sawOriginalRestoredAfterRollback);
        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Empty(Directory.GetFiles(_gameDir, "*.pgrbak", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task StartPreloadThenUpdate_StagesWithoutModifyingLiveFiles_AndUpdateConsumesStagedFilesWithoutRedownload()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(10 * 1024, 5);
        byte[] newExe = new byte[12 * 1024];
        Array.Copy(oldExe, 0, newExe, 0, 2048);
        CreateDeterministicBytes(10 * 1024, 15).CopyTo(newExe.AsSpan(2048));
        byte[] diffBytes = SyntheticHdiffBuilder.BuildHdiff13Zstd(oldExe, newExe, copyLength: 2048);
        byte[] newVersionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        string preloadIndexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.9.0",
                "resources": "launcher/game/G143/4.9.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.9.0/resources/"
              },
              "predownload": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{diffBytes.Length + newVersionBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(diffBytes)}}", "size": {{diffBytes.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(newVersionBytes)}}", "size": {{newVersionBytes.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", preloadIndexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", diffBytes);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/version.json", newVersionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long expectedPreloadSize = diffBytes.Length + newVersionBytes.Length;
        Assert.Equal(expectedPreloadSize, await installer.GetGameSizeInternalAsync(GameInstallerKind.Preload, CancellationToken.None));
        Assert.Equal(0L, await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Preload, CancellationToken.None));

        await installer.StartPreloadInternalAsync(null, null, CancellationToken.None);

        // Live files MUST remain untouched during preload
        Assert.Equal(oldExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal("{package_version:4.9.0}", File.ReadAllText(Path.Combine(_gameDir, "version.json")));

        // Staging files & manifest MUST exist
        string stagingDir = Path.Combine(_gameDir, ".pgr_predownload", "4.10.0");
        Assert.True(File.Exists(Path.Combine(stagingDir, "exe.krdiff")));
        Assert.True(File.Exists(Path.Combine(stagingDir, "version.json")));
        string manifestPath = Path.Combine(stagingDir, "staging-manifest.json");
        Assert.True(File.Exists(manifestPath));

        PgrPreloadStagingManifest? manifest = JsonSerializer.Deserialize(
            File.ReadAllBytes(manifestPath),
            PgrJsonContext.Default.PgrPreloadStagingManifest);
        Assert.NotNull(manifest);
        Assert.Equal("4.10.0", manifest!.TargetVersion);
        Assert.Equal("4.9.0", manifest.SourceVersion);
        Assert.Contains("exe.krdiff", manifest.Entries);
        Assert.Contains("version.json", manifest.Entries);

        Assert.Equal(expectedPreloadSize, await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Preload, CancellationToken.None));

        // Now promote 4.10.0 to default channel and reset request counters
        string liveIndexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{expectedPreloadSize}}
                    }
                  ]
                }
              }
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", liveIndexJson);
        server.ResetRequestCounts();
        gm.InvalidateCache();

        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        // Zero re-downloads of pre-staged files
        Assert.Equal(0, server.GetRequestCount("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff"));
        Assert.Equal(0, server.GetRequestCount("/launcher/game/G143/patch_4.9_4.10/files/version.json"));

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(newVersionBytes, File.ReadAllBytes(Path.Combine(_gameDir, "version.json")));
        Assert.False(Directory.Exists(stagingDir));
    }

    [Fact]
    public async Task StartUpdate_AdversarialPathsInKrzipAndGroupInfos_RejectBeforeAnyDiskIo()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(4096, 1);
        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        byte[] evilZip = CreateZipArchiveBytes(
            ("PGR_Data/ok.txt", Encoding.UTF8.GetBytes("ok")),
            ("../evil_from_zip.txt", Encoding.UTF8.GetBytes("evil")));

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/"
                    }
                  ]
                }
              }
            }
            """;

        string zipPatchIndexJson = $$"""
            {
              "resource": [
                { "dest": "evil.krzip", "md5": "{{Md5Hex(evilZip)}}", "size": {{evilZip.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", zipPatchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/evil.krzip", evilZip);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.StartUpdateInternalAsync(null, null, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_tempDir, "evil_from_zip.txt")));
        Assert.False(File.Exists(Path.Combine(_gameDir, "PGR_Data", "ok.txt")));

        string evilGroupPatchIndexJson = """
            {
              "resource": [],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "abc", "size": 4096 } ],
                  "dstFiles": [ { "dest": "../escaped.exe", "md5": "def", "size": 4096 } ]
                }
              ]
            }
            """;
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", evilGroupPatchIndexJson);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.StartUpdateInternalAsync(null, null, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_tempDir, "escaped.exe")));
    }

    [Fact]
    public async Task StartUpdate_SourceMd5Mismatch_FallsBackToResourceJsonDownload()
    {
        await using var server = new MockKuroServer();

        byte[] expectedOldExe = CreateDeterministicBytes(8192, 10);
        byte[] corruptedOnDiskExe = CreateDeterministicBytes(8192, 99);
        byte[] newExe = CreateDeterministicBytes(8192, 20);
        byte[] diffBytes = SyntheticHdiffBuilder.BuildHdiff13Zstd(expectedOldExe, newExe, copyLength: 1024);
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = corruptedOnDiskExe
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{diffBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(diffBytes)}}", "size": {{diffBytes.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(expectedOldExe)}}", "size": {{expectedOldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", diffBytes);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/PGR.exe", newExe);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(1, server.GetRequestCount("/launcher/game/G143/4.10.0/resources/PGR.exe"));
    }

    [Fact]
    public void HPatchZNative_PatchSectionStreamAndMismatchClassifier_EnforceBoundsAndDetectMismatch()
    {
        string path = Path.Combine(_tempDir, "sections.bin");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("AAAA_SECTION1BBBB_SECTION2"));

        using (var section1 = new HPatchZNative.PatchSectionStream(path, sectionOffset: 0, sectionLength: 13))
        {
            byte[] buf = new byte[64];
            int read = section1.Read(buf, 0, buf.Length);
            Assert.Equal(13, read);
            Assert.Equal("AAAA_SECTION1", Encoding.ASCII.GetString(buf, 0, read));
            Assert.Equal(0, section1.Read(buf, 0, buf.Length));
        }

        Assert.True(HPatchZNative.IsLikelySourceDataMismatch(
            new InvalidOperationException("[HDIFF_PatchInputSizeMismatched] Input file size does not match")));
        Assert.True(HPatchZNative.IsLikelySourceDataMismatch(new FileNotFoundException("missing")));
        Assert.False(HPatchZNative.IsLikelySourceDataMismatch(new InvalidOperationException("generic network timeout")));
    }

    [Fact]
    public async Task StartUpdate_ValidHeaderWithCorruptSectionPayload_FailsMidApplyPatchAndFallsBackToResourceJson()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(8192, 13);
        byte[] newExe = new byte[10240];
        Array.Copy(oldExe, 0, newExe, 0, 2048);
        CreateDeterministicBytes(8192, 27).CopyTo(newExe.AsSpan(2048));
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        byte[] validHeaderCorruptBodyDiff = SyntheticHdiffBuilder.BuildHdiff13Zstd(oldExe, newExe, copyLength: 2048);
        // Flip bytes strictly inside the compressed payload section (near the end) while preserving the valid HDiff13 header.
        for (int i = validHeaderCorruptBodyDiff.Length - 16; i < validHeaderCorruptBodyDiff.Length; i++)
        {
            validHeaderCorruptBodyDiff[i] ^= 0xFF;
        }

        string probePath = Path.Combine(_tempDir, "probe_corrupt_body.krdiff");
        File.WriteAllBytes(probePath, validHeaderCorruptBodyDiff);
        Assert.Equal(oldExe.Length, HPatchZNative.GetExpectedOldSize(probePath));

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{validHeaderCorruptBodyDiff.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(validHeaderCorruptBodyDiff)}}", "size": {{validHeaderCorruptBodyDiff.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", validHeaderCorruptBodyDiff);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/PGR.exe", newExe);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(1, server.GetRequestCount("/launcher/game/G143/4.10.0/resources/PGR.exe"));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, ".pgr_patch_tmp")));
    }

    [Fact]
    public async Task StartUpdate_RuntimeInputSizeMismatchThrowsInvalidOperationException_FallsBackToResourceJson()
    {
        await using var server = new MockKuroServer();

        byte[] expectedOldExe = CreateDeterministicBytes(8192, 15);
        byte[] wrongSizeOnDiskExe = CreateDeterministicBytes(4096, 15);
        byte[] newExe = CreateDeterministicBytes(10240, 31);
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        byte[] dirDiffBytes = SyntheticHdiffBuilder.BuildKuroHdiff19DirZstd("PGR.exe", expectedOldExe, newExe, copyLength: 1024);

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = wrongSizeOnDiskExe
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{dirDiffBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        // srcFiles intentionally omitted so pre-check skips and HPatchZNative.ApplyDirPatch hits SharpHPatchZ InvalidOperationException.
        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "dir.krpdiff", "md5": "{{Md5Hex(dirDiffBytes)}}", "size": {{dirDiffBytes.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "dir.krpdiff",
                  "srcFiles": [],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/dir.krpdiff", dirDiffBytes);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/PGR.exe", newExe);
        server.MapBytes("/launcher/game/G143/4.10.0/resources/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(1, server.GetRequestCount("/launcher/game/G143/4.10.0/resources/PGR.exe"));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, ".pgr_patch_tmp")));
    }

    [Fact]
    public void AtomicSwapBatchWithRollback_LockedBackupDeleteAfterCommit_KeepsCommittedFilesIntact()
    {
        string workDir = Path.Combine(_tempDir, "swap-locked-bak");
        Directory.CreateDirectory(workDir);

        string destA = Path.Combine(workDir, "a.bin");
        string destB = Path.Combine(workDir, "b.bin");
        string stagedA = Path.Combine(workDir, "a.staged");
        string stagedB = Path.Combine(workDir, "b.staged");

        byte[] oldA = Encoding.UTF8.GetBytes("old-a");
        byte[] oldB = Encoding.UTF8.GetBytes("old-b");
        byte[] newA = Encoding.UTF8.GetBytes("new-a-committed");
        byte[] newB = Encoding.UTF8.GetBytes("new-b-committed");

        File.WriteAllBytes(destA, oldA);
        File.WriteAllBytes(destB, oldB);
        File.WriteAllBytes(stagedA, newA);
        File.WriteAllBytes(stagedB, newB);

        FileStream? lockedBackupHandle = null;
        try
        {
            PgrGameInstaller.AtomicSwapBatchWithRollback(
                [
                    new PgrGameInstaller.SwapFileOperation(stagedA, destA),
                    new PgrGameInstaller.SwapFileOperation(stagedB, destB)
                ],
                onBeforeDestinationMove: (_, destinationPath) =>
                {
                    if (string.Equals(destinationPath, destA, StringComparison.OrdinalIgnoreCase))
                    {
                        // Hold a read lock without FileShare.Delete so post-commit .pgrbak deletion fails with IOException.
                        lockedBackupHandle = new FileStream(
                            destinationPath + ".pgrbak",
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read);
                    }
                });

            Assert.Equal(newA, File.ReadAllBytes(destA));
            Assert.Equal(newB, File.ReadAllBytes(destB));
            Assert.False(File.Exists(stagedA));
            Assert.False(File.Exists(stagedB));
        }
        finally
        {
            lockedBackupHandle?.Dispose();
        }
    }

    [Theory]
    [InlineData("PGR_Data/bundle.ab", "../escape.txt")]
    [InlineData("../escape_in.txt", "PGR_Data/bundle.ab")]
    [InlineData("PGR_Data/bundle.ab", "/rooted.txt")]
    [InlineData("PGR_Data/bundle.ab", @"C:\evil.txt")]
    [InlineData("PGR_Data/bundle.ab", "bad\0name.txt")]
    public void HPatchZNative_ApplyDirPatch_UnsafeBinaryHeaderPaths_ThrowsInvalidDataExceptionBeforeWriting(
        string inputPath,
        string outputPath)
    {
        string workDir = Path.Combine(_tempDir, $"hdiff19-unsafe-{Guid.NewGuid():N}");
        string srcDir = Path.Combine(workDir, "src");
        string dstDir = Path.Combine(workDir, "dst");
        Directory.CreateDirectory(Path.Combine(srcDir, "PGR_Data"));

        byte[] oldData = CreateDeterministicBytes(2048, 7);
        byte[] newData = CreateDeterministicBytes(2048, 9);
        File.WriteAllBytes(Path.Combine(srcDir, "PGR_Data", "bundle.ab"), oldData);

        string diffPath = Path.Combine(workDir, "unsafe.krpdiff");
        File.WriteAllBytes(
            diffPath,
            SyntheticHdiffBuilder.BuildKuroHdiff19DirZstdWithPaths(inputPath, outputPath, oldData, newData, copyLength: 512));

        Assert.Throws<InvalidDataException>(() =>
            HPatchZNative.ApplyDirPatch(srcDir, diffPath, dstDir, writeBytesDelegate: null, token: CancellationToken.None));

        Assert.False(Directory.Exists(dstDir));
        Assert.False(File.Exists(Path.Combine(workDir, "escape.txt")));
    }

    [Fact]
    public async Task StartUpdate_UnsafeBinaryHeaderPathInHdiff19_ThrowsInvalidDataExceptionWithoutFallbackOrOutsideWrite()
    {
        await using var server = new MockKuroServer();

        byte[] oldBundle = CreateDeterministicBytes(4096, 17);
        byte[] newBundle = CreateDeterministicBytes(4096, 19);
        byte[] evilDirDiff = SyntheticHdiffBuilder.BuildKuroHdiff19DirZstdWithPaths(
            "PGR_Data/bundle.ab",
            "../evil_from_hdiff.txt",
            oldBundle,
            newBundle,
            copyLength: 512);

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = CreateDeterministicBytes(1024, 1),
            ["PGR_Data/bundle.ab"] = oldBundle
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{evilDirDiff.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "bundle.krpdiff", "md5": "{{Md5Hex(evilDirDiff)}}", "size": {{evilDirDiff.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "bundle.krpdiff",
                  "srcFiles": [ { "dest": "PGR_Data/bundle.ab", "md5": "{{Md5Hex(oldBundle)}}", "size": {{oldBundle.Length}} } ],
                  "dstFiles": [ { "dest": "PGR_Data/bundle.ab", "md5": "{{Md5Hex(newBundle)}}", "size": {{newBundle.Length}} } ]
                }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/bundle.krpdiff", evilDirDiff);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", """{"resource":[]}""");

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.StartUpdateInternalAsync(null, null, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_tempDir, "evil_from_hdiff.txt")));
        Assert.Equal(0, server.GetRequestCount("/launcher/game/G143/4.10.0/resource.json"));
    }

    [Fact]
    public async Task StartUpdate_Hdiff19WithSameFilePairs_ValidatesDiffOldSizeOnlyAndAppliesFromInstallDir()
    {
        await using var server = new MockKuroServer();

        byte[] oldBundle = CreateDeterministicBytes(8192, 5);
        byte[] newBundle = new byte[10240];
        Array.Copy(oldBundle, 0, newBundle, 0, 2048);
        CreateDeterministicBytes(8192, 8).CopyTo(newBundle.AsSpan(2048));
        byte[] unchangedBytes = CreateDeterministicBytes(16384, 33);
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        byte[] dirDiffBytes = SyntheticHdiffBuilder.BuildKuroHdiff19DirZstdWithSameFilePair(
            "PGR_Data/bundle.ab",
            oldBundle,
            newBundle,
            copyLength: 2048,
            "PGR_Data/unchanged.bin",
            unchangedBytes.Length);

        string probePath = Path.Combine(_tempDir, "samefile_probe.krpdiff");
        File.WriteAllBytes(probePath, dirDiffBytes);

        DiffOldSizeInfo oldSizeInfo = HPatchZNative.GetExpectedOldSizeInfo(probePath);
        Assert.Equal(oldBundle.Length, oldSizeInfo.DiffOldSize);
        Assert.Equal(unchangedBytes.Length, oldSizeInfo.SameFilePairSize);
        Assert.Equal(oldBundle.Length, HPatchZNative.GetExpectedOldSize(probePath));

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = CreateDeterministicBytes(1024, 1),
            ["PGR_Data/bundle.ab"] = oldBundle,
            ["PGR_Data/unchanged.bin"] = unchangedBytes
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{dirDiffBytes.Length + versionBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "bundle.krpdiff", "md5": "{{Md5Hex(dirDiffBytes)}}", "size": {{dirDiffBytes.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}}, "fromFolder": "launcher/game/G143/4.10.0/override/" }
              ],
              "groupInfos": [
                {
                  "dest": "bundle.krpdiff",
                  "srcFiles": [ { "dest": "PGR_Data/bundle.ab", "md5": "{{Md5Hex(oldBundle)}}", "size": {{oldBundle.Length}} } ],
                  "dstFiles": [ { "dest": "PGR_Data/bundle.ab", "md5": "{{Md5Hex(newBundle)}}", "size": {{newBundle.Length}} } ]
                }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/bundle.krpdiff", dirDiffBytes);
        server.MapBytes("/launcher/game/G143/4.10.0/override/version.json", versionBytes);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);
        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(newBundle, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "bundle.ab")));
        Assert.Equal(unchangedBytes, File.ReadAllBytes(Path.Combine(_gameDir, "PGR_Data", "unchanged.bin")));
        Assert.False(Directory.Exists(Path.Combine(_gameDir, ".pgr_patch_tmp")));
    }

    [Fact]
    public async Task GetGameSizeAndDownloadedSize_WhenPatchConfigExists_TracksPatchBytesAndCapsToPatchSize()
    {
        await using var server = new MockKuroServer();

        byte[] existingBigExe = CreateDeterministicBytes(32 * 1024, 1);
        byte[] existingBigPak = CreateDeterministicBytes(48 * 1024, 2);
        byte[] newBigExe = CreateDeterministicBytes(32 * 1024, 3);
        byte[] newBigPak = CreateDeterministicBytes(48 * 1024, 4);
        byte[] diffBytes = CreateDeterministicBytes(3072, 9);
        byte[] versionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");
        long patchTotalSize = diffBytes.Length + versionBytes.Length;

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = existingBigExe,
            ["PGR_Data/big.pak"] = existingBigPak
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{patchTotalSize}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(diffBytes)}}", "size": {{diffBytes.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes)}}", "size": {{versionBytes.Length}} }
              ]
            }
            """;

        string resourceJson = $$"""
            {
              "resource": [
                { "dest": "PGR.exe", "md5": "{{Md5Hex(existingBigExe)}}", "size": {{existingBigExe.Length}} },
                { "dest": "PGR_Data/big.pak", "md5": "{{Md5Hex(existingBigPak)}}", "size": {{existingBigPak.Length}} }
              ]
            }
            """;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapJson("/launcher/game/G143/4.10.0/resource.json", resourceJson);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long expectedUpdateSize = await installer.GetGameSizeInternalAsync(GameInstallerKind.Update, CancellationToken.None);
        long initialDownloaded = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update, CancellationToken.None);
        Assert.Equal(patchTotalSize, expectedUpdateSize);
        Assert.Equal(0L, initialDownloaded);
        Assert.True(initialDownloaded <= expectedUpdateSize);

        // Partial .pgrdl inside .pgr_patch_tmp/downloads/ is counted accurately
        string dlDir = Path.Combine(_gameDir, ".pgr_patch_tmp", "downloads");
        Directory.CreateDirectory(dlDir);
        File.WriteAllBytes(Path.Combine(dlDir, "exe.krdiff.pgrdl"), diffBytes[..1500]);

        long partialDownloaded = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update, CancellationToken.None);
        Assert.Equal(1500L, partialDownloaded);
        Assert.True(partialDownloaded <= expectedUpdateSize);

        // Preloaded patch file inside .pgr_predownload/4.10.0/ is counted and never exceeds Update total
        string preloadDir = Path.Combine(_gameDir, ".pgr_predownload", "4.10.0");
        Directory.CreateDirectory(preloadDir);
        File.WriteAllBytes(Path.Combine(preloadDir, "exe.krdiff"), diffBytes);

        long preloadedDownloaded = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update, CancellationToken.None);
        Assert.Equal(diffBytes.Length, preloadedDownloaded);
        Assert.True(preloadedDownloaded <= expectedUpdateSize);
    }

    [Fact]
    public async Task StartUpdate_CancelledMidPatch_PreservesPatchTempReportsDownloadedSizeAndResumesWithoutRedownloading()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(16 * 1024, 1);
        byte[] newExe = new byte[20 * 1024];
        Array.Copy(oldExe, 0, newExe, 0, 4096);
        CreateDeterministicBytes(16 * 1024, 2).CopyTo(newExe.AsSpan(4096));

        byte[] singleDiffBytes = SyntheticHdiffBuilder.BuildHdiff13Zstd(oldExe, newExe, copyLength: 4096);
        byte[] directVersionBytes = Encoding.UTF8.GetBytes("{package_version:4.10.0}");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.10.0",
                "resources": "launcher/game/G143/4.10.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.10.0/resources/",
                "config": {
                  "version": "4.10.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.10/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.10/files/",
                      "size": {{singleDiffBytes.Length + directVersionBytes.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(singleDiffBytes)}}", "size": {{singleDiffBytes.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(directVersionBytes)}}", "size": {{directVersionBytes.Length}}, "fromFolder": "launcher/game/G143/4.10.0/override/" }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe)}}", "size": {{newExe.Length}} } ]
                }
              ]
            }
            """;

        using var cts = new CancellationTokenSource();
        int cancelOnce = 0;

        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.10/patchIndex.json", patchIndexJson);
        server.MapBytes("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff", singleDiffBytes);
        server.MapHandler("/launcher/game/G143/4.10.0/override/version.json", async ctx =>
        {
            if (Interlocked.Exchange(ref cancelOnce, 1) == 0)
            {
                cts.Cancel();
                await Task.Delay(50).ConfigureAwait(false);
                ctx.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                return;
            }

            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.ContentLength64 = directVersionBytes.LongLength;
            await ctx.Response.OutputStream.WriteAsync(directVersionBytes).ConfigureAwait(false);
        });

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.StartUpdateInternalAsync(null, null, cts.Token));

        string patchTempDir = Path.Combine(_gameDir, ".pgr_patch_tmp");
        string stagedDiffPath = Path.Combine(patchTempDir, "downloads", "exe.krdiff");
        string patchStatePath = Path.Combine(patchTempDir, ".patch-state.txt");

        Assert.True(File.Exists(stagedDiffPath));
        Assert.True(File.Exists(patchStatePath));
        Assert.Equal("4.9.0|4.10.0|launcher/game/G143/patch_4.9_4.10/patchIndex.json", File.ReadAllText(patchStatePath).Trim());
        Assert.Equal(1, server.GetRequestCount("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff"));

        long downloadedDuringResume = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update, CancellationToken.None);
        Assert.Equal(singleDiffBytes.Length, downloadedDuringResume);

        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.Equal(1, server.GetRequestCount("/launcher/game/G143/patch_4.9_4.10/files/exe.krdiff"));
        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(directVersionBytes, File.ReadAllBytes(Path.Combine(_gameDir, "version.json")));
        Assert.False(Directory.Exists(patchTempDir));
    }

    [Fact]
    public async Task StartUpdate_WhenPatchTargetChanges_WipesStalePatchTempAndIgnoresStaleDownloadedSize()
    {
        await using var server = new MockKuroServer();

        byte[] oldExe = CreateDeterministicBytes(16 * 1024, 3);
        byte[] newExe411 = new byte[20 * 1024];
        Array.Copy(oldExe, 0, newExe411, 0, 4096);
        new Random(411).NextBytes(newExe411.AsSpan(4096));

        byte[] diffBytes411 = SyntheticHdiffBuilder.BuildHdiff13Zstd(oldExe, newExe411, copyLength: 4096);
        Assert.True(diffBytes411.Length > 2048);
        byte[] versionBytes411 = Encoding.UTF8.GetBytes("{package_version:4.11.0}");

        SeedInstalledGame("4.9.0", new Dictionary<string, byte[]>
        {
            ["PGR.exe"] = oldExe
        });

        string patchTempDir = Path.Combine(_gameDir, ".pgr_patch_tmp");
        string dlDir = Path.Combine(patchTempDir, "downloads");
        Directory.CreateDirectory(dlDir);
        File.WriteAllText(
            Path.Combine(patchTempDir, ".patch-state.txt"),
            "4.9.0|4.10.0|launcher/game/G143/patch_4.9_4.10/patchIndex.json");
        File.WriteAllBytes(Path.Combine(dlDir, "exe.krdiff.pgrdl"), CreateDeterministicBytes(1024, 77));

        string indexJson = $$"""
            {
              "default": {
                "cdnList": [{ "url": "{{server.BaseUri}}", "P": 1000 }],
                "version": "4.11.0",
                "resources": "launcher/game/G143/4.11.0/resource.json",
                "resourcesBasePath": "launcher/game/G143/4.11.0/resources/",
                "config": {
                  "version": "4.11.0",
                  "patchConfig": [
                    {
                      "version": "4.9.0",
                      "indexFile": "launcher/game/G143/patch_4.9_4.11/patchIndex.json",
                      "baseUrl": "launcher/game/G143/patch_4.9_4.11/files/",
                      "size": {{diffBytes411.Length + versionBytes411.Length}}
                    }
                  ]
                }
              }
            }
            """;

        string patchIndexJson = $$"""
            {
              "resource": [
                { "dest": "exe.krdiff", "md5": "{{Md5Hex(diffBytes411)}}", "size": {{diffBytes411.Length}} },
                { "dest": "version.json", "md5": "{{Md5Hex(versionBytes411)}}", "size": {{versionBytes411.Length}} }
              ],
              "groupInfos": [
                {
                  "dest": "exe.krdiff",
                  "srcFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(oldExe)}}", "size": {{oldExe.Length}} } ],
                  "dstFiles": [ { "dest": "PGR.exe", "md5": "{{Md5Hex(newExe411)}}", "size": {{newExe411.Length}} } ]
                }
              ]
            }
            """;

        bool sawRangeHeader = false;
        server.MapJson("/launcher/game/G143/50015_TestToken123/index.json", indexJson);
        server.MapJson("/launcher/game/G143/patch_4.9_4.11/patchIndex.json", patchIndexJson);
        server.MapHandler("/launcher/game/G143/patch_4.9_4.11/files/exe.krdiff", async ctx =>
        {
            if (!string.IsNullOrEmpty(ctx.Request.Headers["Range"]))
            {
                sawRangeHeader = true;
            }

            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.ContentLength64 = diffBytes411.LongLength;
            await ctx.Response.OutputStream.WriteAsync(diffBytes411).ConfigureAwait(false);
        });
        server.MapBytes("/launcher/game/G143/patch_4.9_4.11/files/version.json", versionBytes411);

        using HttpClient http = CreateNoAutoDecompressHttpClient();
        var store = new PgrPluginSettingsStore(_settingsDir);
        using var gm = new PgrGameManager(CreateMockRegion(server.BaseUri.ToString()), store, http);
        gm.SetGamePath(_gameDir);

        using var installer = new PgrGameInstaller(gm, http, _cacheDir);

        long staleIgnoredDownloaded = await installer.GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update, CancellationToken.None);
        Assert.Equal(0L, staleIgnoredDownloaded);

        await installer.StartUpdateInternalAsync(null, null, CancellationToken.None);

        Assert.False(sawRangeHeader);
        Assert.Equal(newExe411, File.ReadAllBytes(Path.Combine(_gameDir, "PGR.exe")));
        Assert.Equal(versionBytes411, File.ReadAllBytes(Path.Combine(_gameDir, "version.json")));
        Assert.False(Directory.Exists(patchTempDir));

        KuroLauncherDownloadConfig? cfg = JsonSerializer.Deserialize(
            File.ReadAllBytes(Path.Combine(_gameDir, "launcherDownloadConfig.json")),
            PgrJsonContext.Default.KuroLauncherDownloadConfig);
        Assert.NotNull(cfg);
        Assert.Equal("4.11.0", cfg!.Version);
    }

    private static class SyntheticHdiffBuilder
    {
        public static byte[] BuildHdiff13Zstd(byte[] oldBytes, byte[] newBytes, int copyLength)
        {
            byte[] body = BuildHdiff13Body(oldBytes.Length, newBytes, copyLength);
            byte[] sig = "HDIFF13&zstd\0"u8.ToArray();

            using var ms = new MemoryStream(sig.Length + body.Length);
            ms.Write(sig);
            ms.Write(body);
            return ms.ToArray();
        }

        public static byte[] BuildKuroHdiff19DirZstd(string relativePath, byte[] oldBytes, byte[] newBytes, int copyLength) =>
            BuildKuroHdiff19DirZstdWithPaths(relativePath, relativePath, oldBytes, newBytes, copyLength);

        public static byte[] BuildKuroHdiff19DirZstdWithPaths(
            string inputRelativePath,
            string outputRelativePath,
            byte[] oldBytes,
            byte[] newBytes,
            int copyLength)
        {
            byte[] inputPathBytes = Encoding.UTF8.GetBytes(inputRelativePath + "\0");
            byte[] outputPathBytes = Encoding.UTF8.GetBytes(outputRelativePath + "\0");
            using var headMs = new MemoryStream();
            headMs.Write(inputPathBytes);
            headMs.Write(outputPathBytes);
            WriteLong7Bit(headMs, 0);
            WriteLong7Bit(headMs, 0);
            // Kuro Games directory header extensions
            WriteLong7Bit(headMs, oldBytes.Length);
            WriteLong7Bit(headMs, newBytes.Length);
            WriteLong7Bit(headMs, 0);
            byte[] headRaw = headMs.ToArray();

            using var diffMs = new MemoryStream();
            diffMs.Write("HDIFF19&zstd\0"u8);
            diffMs.WriteByte(1); // isInputDir
            diffMs.WriteByte(1); // isOutputDir
            WriteLong7Bit(diffMs, 1); // inputPathCount
            WriteLong7Bit(diffMs, inputPathBytes.Length);
            WriteLong7Bit(diffMs, 1); // outputPathCount
            WriteLong7Bit(diffMs, outputPathBytes.Length);
            WriteLong7Bit(diffMs, 1); // inputRefFileCount
            WriteLong7Bit(diffMs, oldBytes.Length);
            WriteLong7Bit(diffMs, 1); // outputRefFileCount
            WriteLong7Bit(diffMs, newBytes.Length);
            WriteLong7Bit(diffMs, 0); // sameFilePairCount
            WriteLong7Bit(diffMs, 0); // sameFileTotalSize
            WriteLong7Bit(diffMs, 0); // newExecuteCount
            WriteLong7Bit(diffMs, 0); // privateReservedDataSize
            WriteLong7Bit(diffMs, 0); // privateExternDataSize
            WriteLong7Bit(diffMs, 0); // externDataSize
            WriteLong7Bit(diffMs, headRaw.Length);
            WriteLong7Bit(diffMs, 0); // headDataCompressedSize
            WriteLong7Bit(diffMs, 0); // checksumByteSize
            diffMs.Write(headRaw);
            diffMs.Write("HDIFF13&zstd\0"u8);
            diffMs.Write(BuildHdiff13Body(oldBytes.Length, newBytes, copyLength));
            return diffMs.ToArray();
        }

        public static byte[] BuildKuroHdiff19DirZstdWithSameFilePair(
            string diffRelativePath,
            byte[] oldBytes,
            byte[] newBytes,
            int copyLength,
            string sameFileRelativePath,
            long sameFileSize)
        {
            byte[] diffPathBytes = Encoding.UTF8.GetBytes(diffRelativePath + "\0");
            byte[] samePathBytes = Encoding.UTF8.GetBytes(sameFileRelativePath + "\0");
            int pathListBytesLen = diffPathBytes.Length + samePathBytes.Length;

            using var headMs = new MemoryStream();
            headMs.Write(diffPathBytes);
            headMs.Write(samePathBytes);
            headMs.Write(diffPathBytes);
            headMs.Write(samePathBytes);
            WriteLong7Bit(headMs, 0); // inputRefIndexList[0] = 0
            WriteLong7Bit(headMs, 0); // outputRefIndexList[0] = 0
            // Kuro Games directory header extensions
            WriteLong7Bit(headMs, oldBytes.Length);
            WriteLong7Bit(headMs, newBytes.Length);
            WriteLong7Bit(headMs, 0);
            // sameFilePairList[0] = (newIndex: 1, oldIndex: 1)
            WriteLong7Bit(headMs, 1);
            WriteLong7Bit(headMs, 1);
            byte[] headRaw = headMs.ToArray();

            using var diffMs = new MemoryStream();
            diffMs.Write("HDIFF19&zstd\0"u8);
            diffMs.WriteByte(1); // isInputDir
            diffMs.WriteByte(1); // isOutputDir
            WriteLong7Bit(diffMs, 2); // inputPathCount
            WriteLong7Bit(diffMs, pathListBytesLen);
            WriteLong7Bit(diffMs, 2); // outputPathCount
            WriteLong7Bit(diffMs, pathListBytesLen);
            WriteLong7Bit(diffMs, 1); // inputRefFileCount
            WriteLong7Bit(diffMs, oldBytes.Length);
            WriteLong7Bit(diffMs, 1); // outputRefFileCount
            WriteLong7Bit(diffMs, newBytes.Length);
            WriteLong7Bit(diffMs, 1); // sameFilePairCount
            WriteLong7Bit(diffMs, sameFileSize); // sameFileTotalSize
            WriteLong7Bit(diffMs, 0); // newExecuteCount
            WriteLong7Bit(diffMs, 0); // privateReservedDataSize
            WriteLong7Bit(diffMs, 0); // privateExternDataSize
            WriteLong7Bit(diffMs, 0); // externDataSize
            WriteLong7Bit(diffMs, headRaw.Length);
            WriteLong7Bit(diffMs, 0); // headDataCompressedSize
            WriteLong7Bit(diffMs, 0); // checksumByteSize
            diffMs.Write(headRaw);
            diffMs.Write("HDIFF13&zstd\0"u8);
            diffMs.Write(BuildHdiff13Body(oldBytes.Length, newBytes, copyLength));
            return diffMs.ToArray();
        }

        private static byte[] BuildHdiff13Body(long oldLen, byte[] newBytes, int copyLength)
        {
            using var coverMs = new MemoryStream();
            WriteLong7BitWithTag(coverMs, 0, tagBit: 1, tagValue: 0);
            WriteLong7Bit(coverMs, 0);
            WriteLong7Bit(coverMs, copyLength);
            byte[] coverRaw = coverMs.ToArray();
            byte[] coverZstd = CompressZstd(coverRaw);

            using var rleCtrlMs = new MemoryStream();
            if (newBytes.Length > 0)
            {
                WriteLong7BitWithTag(rleCtrlMs, newBytes.Length - 1, tagBit: 2, tagValue: 0);
            }

            byte[] rleCtrlRaw = rleCtrlMs.ToArray();
            byte[] rleCtrlZstd = rleCtrlRaw.Length > 0 ? CompressZstd(rleCtrlRaw) : [];

            byte[] newDiffRaw = newBytes[copyLength..];
            byte[] newDiffZstd = newDiffRaw.Length > 0 ? CompressZstd(newDiffRaw) : [];

            using var bodyMs = new MemoryStream();
            WriteLong7Bit(bodyMs, newBytes.Length);
            WriteLong7Bit(bodyMs, oldLen);
            WriteLong7Bit(bodyMs, 1); // coverCount
            WriteLong7Bit(bodyMs, coverRaw.Length);
            WriteLong7Bit(bodyMs, coverZstd.Length);
            WriteLong7Bit(bodyMs, rleCtrlRaw.Length);
            WriteLong7Bit(bodyMs, rleCtrlZstd.Length);
            WriteLong7Bit(bodyMs, 0);
            WriteLong7Bit(bodyMs, 0);
            WriteLong7Bit(bodyMs, newDiffRaw.Length);
            WriteLong7Bit(bodyMs, newDiffZstd.Length);
            bodyMs.Write(coverZstd);
            bodyMs.Write(rleCtrlZstd);
            bodyMs.Write(newDiffZstd);
            return bodyMs.ToArray();
        }

        private static byte[] CompressZstd(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var zstd = new ZstandardStream(ms, CompressionMode.Compress, leaveOpen: true))
            {
                zstd.Write(data, 0, data.Length);
            }

            return ms.ToArray();
        }

        private static void WriteLong7Bit(Stream stream, long value) =>
            WriteLong7BitWithTag(stream, value, tagBit: 0, tagValue: 0);

        private static void WriteLong7BitWithTag(Stream stream, long value, int tagBit, int tagValue)
        {
            int firstBits = 7 - tagBit;
            long firstMask = (1L << firstBits) - 1L;
            if (value <= firstMask)
            {
                byte b = (byte)(((tagValue << (8 - tagBit)) & 0xFF) | (int)value);
                stream.WriteByte(b);
                return;
            }

            long v = value;
            var chunks = new List<int>();
            while (v > firstMask)
            {
                chunks.Add((int)(v & 0x7FL));
                v >>= 7;
            }

            byte b0 = (byte)(((tagValue << (8 - tagBit)) & 0xFF) | (1 << firstBits) | (int)v);
            stream.WriteByte(b0);
            for (int i = chunks.Count - 1; i >= 0; i--)
            {
                int cont = i > 0 ? 0x80 : 0;
                stream.WriteByte((byte)(cont | chunks[i]));
            }
        }
    }
}
