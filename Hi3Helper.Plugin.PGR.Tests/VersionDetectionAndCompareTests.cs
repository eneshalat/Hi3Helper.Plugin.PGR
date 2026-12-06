using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.PGR.Utils;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class VersionDetectionAndCompareTests : IDisposable
{
    private readonly string _tempRoot;

    public VersionDetectionAndCompareTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pgr-ver-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("4.7", "4.7.0", 0)]
    [InlineData("4.7", "4.7.0.0", 0)]
    [InlineData("v4.7.0", "4.7", 0)]
    [InlineData(" V4.9.1 ", "4.9.1.0", 0)]
    [InlineData("4", "4.0.0.0", 0)]
    [InlineData("4.9.0", "4.9.1", -1)]
    [InlineData("4.9.1", "4.9.0", 1)]
    [InlineData("2.17.0.0", "4.9.0", -1)]
    [InlineData("4.10.0", "4.9.1", 1)]
    [InlineData("4.9.1.0", "4.9.1.2", -1)]
    public void Compare_ZeroPaddedSemanticVersions_MatchesExpectedOrder(string left, string right, int expectedSign)
    {
        int cmp = PgrVersionComparer.Compare(left, right);
        Assert.Equal(expectedSign, Math.Sign(cmp));
        Assert.Equal(expectedSign == 0, PgrVersionComparer.AreEqual(left, right));
    }

    [Theory]
    [InlineData("4", 4, 0, 0, 0, "4.0.0")]
    [InlineData("4.7", 4, 7, 0, 0, "4.7.0")]
    [InlineData("4.9.1", 4, 9, 1, 0, "4.9.1")]
    [InlineData("v4.9.1.2", 4, 9, 1, 2, "4.9.1.2")]
    public void TryParseGameVersion_AndToNormalizedString_ReturnsExpectedSegments(
        string raw,
        int major,
        int minor,
        int build,
        int revision,
        string expectedNormalized)
    {
        Assert.True(PgrVersionComparer.TryParseGameVersion(raw, out GameVersion parsed));
        Assert.Equal(major, parsed.Major);
        Assert.Equal(minor, parsed.Minor);
        Assert.Equal(build, parsed.Build);
        Assert.Equal(revision, parsed.Revision);
        Assert.Equal(expectedNormalized, PgrVersionComparer.ToNormalizedString(parsed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v")]
    [InlineData("vv1.0")]
    [InlineData("4.9.1f1")]
    [InlineData("4..0")]
    [InlineData(".4.0")]
    [InlineData("4.9.")]
    [InlineData("-1.0")]
    [InlineData("1.2.3.4.5")]
    [InlineData("abc")]
    public void TryParseSegments_InvalidInputs_ReturnFalse(string invalid)
    {
        Assert.False(PgrVersionComparer.TryParseSegments(invalid, out _, out _, out _, out _));
        Assert.False(PgrVersionComparer.TryParseGameVersion(invalid, out _));
        Assert.False(PgrVersionComparer.AreEqual(invalid, "4.9.0"));
        Assert.Throws<FormatException>(() => PgrVersionComparer.Compare(invalid, "4.9.0"));
    }

    [Fact]
    public void Compare_GameVersionStructs_OrdersCorrectly()
    {
        var v490 = new GameVersion(4, 9, 0, 0);
        var v491 = new GameVersion(4, 9, 1, 0);
        var v470 = new GameVersion(4, 7);

        Assert.Equal(0, PgrVersionComparer.Compare(v470, new GameVersion(4, 7, 0, 0)));
        Assert.True(PgrVersionComparer.Compare(v490, v491) < 0);
        Assert.True(PgrVersionComparer.Compare(v491, v490) > 0);
    }

    [Fact]
    public void DetectInstalledVersion_LauncherDownloadConfig_TakesPrecedenceOverVersionJsonAndUnity()
    {
        string dir = CreateCaseDir("precedence");
        File.WriteAllText(Path.Combine(dir, "launcherDownloadConfig.json"), """{"version":"4.10.0","reUseVersion":"4.9.0","state":"finish"}""");
        File.WriteAllText(Path.Combine(dir, "version.json"), "{package_version:4.9.1}");
        WriteSyntheticGlobalGameManagers(dir, "2021.3.28f1", "kurogame", "PGR", "4.8.0");

        string? detected = UnityVersionReader.DetectInstalledVersion(dir);
        Assert.Equal("4.10.0", detected);
    }

    [Theory]
    [InlineData("{package_version:4.9.1}", "4.9.1")]
    [InlineData("{\"package_version\":\"4.9.1\"}", "4.9.1")]
    [InlineData("  { \"package_version\" : \"4.9.0.1\" }  ", "4.9.0.1")]
    public void DetectInstalledVersion_FallsBackToRootVersionJson(string versionJsonContent, string expectedVersion)
    {
        string dir = CreateCaseDir("version-json");
        File.WriteAllText(Path.Combine(dir, "version.json"), versionJsonContent);
        WriteSyntheticGlobalGameManagers(dir, "2021.3.28f1", "kurogame", "PGR", "4.8.0");

        string? detected = UnityVersionReader.DetectInstalledVersion(dir);
        Assert.Equal(expectedVersion, detected);
    }

    [Fact]
    public void DetectInstalledVersion_CorruptLauncherConfig_FallsBackToVersionJson()
    {
        string dir = CreateCaseDir("corrupt-launcher-config");
        File.WriteAllText(Path.Combine(dir, "launcherDownloadConfig.json"), "{not valid json");
        File.WriteAllText(Path.Combine(dir, "version.json"), "{package_version:4.9.1}");

        string? detected = UnityVersionReader.DetectInstalledVersion(dir);
        Assert.Equal("4.9.1", detected);
    }

    [Fact]
    public void DetectInstalledVersion_SyntheticGlobalGameManagers_IgnoresEngineVersionsAndExtractsBundleVersion()
    {
        string dir = CreateCaseDir("unity-binary");
        WriteSyntheticGlobalGameManagers(
            dir,
            engineVersion: "2021.3.28f1",
            companyName: "kurogame",
            productName: "PGR",
            bundleVersion: "4.9.1",
            extraEngineNumericStrings: ["2021.3.28", "2022.3.10", "6000.0.23"]);

        string? detected = UnityVersionReader.DetectInstalledVersion(dir);
        Assert.Equal("4.9.1", detected);
    }

    [Theory]
    [InlineData("Kuro Game", "战双帕弥什", "4.9.1")]
    [InlineData("Other", "Punishing: Gray Raven", "4.8.0")]
    public void TryReadUnityGlobalGameManagersVersion_SupportsChineseAndEnglishProductMarkers(
        string companyName,
        string productName,
        string bundleVersion)
    {
        string dir = CreateCaseDir("unity-markers");
        WriteSyntheticGlobalGameManagers(dir, "2022.3.15f1", companyName, productName, bundleVersion);

        Assert.Equal(bundleVersion, UnityVersionReader.TryReadUnityGlobalGameManagersVersion(dir));
    }

    [Fact]
    public void TryReadUnityGlobalGameManagersVersion_TruncatedOrCorruptBinary_ReturnsNullSafely()
    {
        string dir = CreateCaseDir("unity-truncated");
        string dataDir = Path.Combine(dir, "PGR_Data");
        Directory.CreateDirectory(dataDir);

        // Truncated right after length prefix claiming 16 bytes
        byte[] truncated = new byte[32];
        Encoding.ASCII.GetBytes("kurogame").CopyTo(truncated, 0);
        BinaryPrimitives.WriteInt32LittleEndian(truncated.AsSpan(16, 4), 16);
        Encoding.ASCII.GetBytes("4.9.1").CopyTo(truncated, 20);
        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), truncated);

        Assert.Null(UnityVersionReader.TryReadUnityGlobalGameManagersVersion(dir));
        Assert.Null(UnityVersionReader.DetectInstalledVersion(dir));
    }

    [Fact]
    public void DetectInstalledVersion_MissingDirectory_ReturnsNull()
    {
        string missing = Path.Combine(_tempRoot, "does-not-exist");
        Assert.Null(UnityVersionReader.DetectInstalledVersion(missing));
    }

    [Fact]
    public void PgrAssets_ReturnsValidRawBase64JpegIconAndPoster()
    {
        string iconBase64 = PgrAssets.GetPluginAppIconBase64();
        string posterBase64 = PgrAssets.GetNotificationPosterBase64();

        Assert.False(iconBase64.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        Assert.False(posterBase64.StartsWith("data:", StringComparison.OrdinalIgnoreCase));

        byte[] iconBytes = Convert.FromBase64String(iconBase64);
        byte[] posterBytes = Convert.FromBase64String(posterBase64);

        Assert.True(iconBytes.Length > 10_000);
        Assert.True(posterBytes.Length > 10_000);
        Assert.Equal([0xFF, 0xD8, 0xFF], iconBytes[..3]);
        Assert.Equal([0xFF, 0xD8, 0xFF], posterBytes[..3]);
    }

    private string CreateCaseDir(string name)
    {
        string dir = Path.Combine(_tempRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteSyntheticGlobalGameManagers(
        string installDir,
        string engineVersion,
        string companyName,
        string productName,
        string bundleVersion,
        string[]? extraEngineNumericStrings = null)
    {
        string dataDir = Path.Combine(installDir, "PGR_Data");
        Directory.CreateDirectory(dataDir);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Simulated Unity serialized asset header with null-terminated engine version
        bw.Write(new byte[20]);
        bw.Write(Encoding.ASCII.GetBytes(engineVersion));
        bw.Write((byte)0);
        bw.Write(new byte[64]);

        WriteUnityString(bw, companyName);
        WriteUnityString(bw, productName);

        if (extraEngineNumericStrings is not null)
        {
            foreach (string decoy in extraEngineNumericStrings)
            {
                WriteUnityString(bw, decoy);
            }
        }

        WriteUnityString(bw, bundleVersion);
        bw.Write(new byte[32]);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), ms.ToArray());
    }

    private static void WriteUnityString(BinaryWriter bw, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        int padding = (4 - (utf8.Length % 4)) % 4;
        for (int i = 0; i < padding; i++)
        {
            bw.Write((byte)0);
        }
    }
}
