using System;
using System.IO;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _tempDir;

    public SettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-settings-tests-{Guid.NewGuid():N}");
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

    [Fact]
    public void GetPresetSettings_WhenFileMissing_ReturnsEmptyDefaults()
    {
        var store = new PgrPluginSettingsStore(_tempDir);

        PgrPresetUserSettings settings = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);

        Assert.NotNull(settings);
        Assert.Null(settings.CustomLaunchArguments);
        Assert.Null(settings.TokenOverride);
        Assert.Null(settings.AppIdOverride);
        Assert.Null(settings.DiscoveryUrlOverride);
        Assert.Null(settings.SelfUpdateCdnOverride);
    }

    [Fact]
    public void SavePresetSettings_PersistsRoundTripAndLeavesNoTempFiles()
    {
        var store = new PgrPluginSettingsStore(_tempDir);
        var expected = new PgrPresetUserSettings
        {
            CustomLaunchArguments = "-popupwindow -screen-width 1920",
            TokenOverride = "CustomToken123",
            AppIdOverride = "99999",
            DiscoveryUrlOverride = "https://custom.example.com",
            SelfUpdateCdnOverride = "https://selfupdate.example.com/pgr/"
        };

        store.SavePresetSettings(PgrRegionDefinition.Global.ProfileName, expected);

        string[] leftoverTmp = Directory.GetFiles(_tempDir, "*.tmp");
        Assert.Empty(leftoverTmp);

        var reloadedStore = new PgrPluginSettingsStore(_tempDir);
        PgrPresetUserSettings actual = reloadedStore.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);

        Assert.Equal(expected.CustomLaunchArguments, actual.CustomLaunchArguments);
        Assert.Equal(expected.TokenOverride, actual.TokenOverride);
        Assert.Equal(expected.AppIdOverride, actual.AppIdOverride);
        Assert.Equal(expected.DiscoveryUrlOverride, actual.DiscoveryUrlOverride);
        Assert.Equal(expected.SelfUpdateCdnOverride, actual.SelfUpdateCdnOverride);
    }

    [Fact]
    public void SavePresetSettings_IsolatesGlobalAndCnRegions()
    {
        var store = new PgrPluginSettingsStore(_tempDir);

        store.SavePresetSettings(
            PgrRegionDefinition.Global.ProfileName,
            new PgrPresetUserSettings
            {
                CustomLaunchArguments = "-global-arg",
                TokenOverride = "GlobalToken"
            });

        store.SavePresetSettings(
            PgrRegionDefinition.CnOfficial.ProfileName,
            new PgrPresetUserSettings
            {
                CustomLaunchArguments = "-cn-arg",
                TokenOverride = "CnToken",
                AppIdOverride = "10012"
            });

        var reloaded = new PgrPluginSettingsStore(_tempDir);
        PgrPresetUserSettings global = reloaded.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
        PgrPresetUserSettings cn = reloaded.GetPresetSettings(PgrRegionDefinition.CnOfficial.ProfileName);

        Assert.Equal("-global-arg", global.CustomLaunchArguments);
        Assert.Equal("GlobalToken", global.TokenOverride);
        Assert.Null(global.AppIdOverride);

        Assert.Equal("-cn-arg", cn.CustomLaunchArguments);
        Assert.Equal("CnToken", cn.TokenOverride);
        Assert.Equal("10012", cn.AppIdOverride);
    }

    [Theory]
    [InlineData("{ truncated json")]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("not json at all")]
    [InlineData("{\"presets\": \"wrong-type\"}")]
    public void GetPresetSettings_WhenFileCorrupt_RecoversGracefullyWithDefaults(string corruptPayload)
    {
        string settingsPath = Path.Combine(_tempDir, "pgr-plugin-settings.json");
        File.WriteAllText(settingsPath, corruptPayload);

        var store = new PgrPluginSettingsStore(_tempDir);
        PgrPresetUserSettings settings = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);

        Assert.NotNull(settings);
        Assert.Null(settings.TokenOverride);
        Assert.Null(settings.CustomLaunchArguments);
    }
}
