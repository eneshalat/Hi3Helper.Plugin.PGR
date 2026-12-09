using System;
using System.IO;
using System.Text.Json;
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
        Assert.Null(settings.DisplayMode);
        Assert.Null(settings.ResolutionWidth);
        Assert.Null(settings.ResolutionHeight);
        Assert.Null(settings.VSyncEnabled);
        Assert.Null(settings.FpsLimitIndex);
        Assert.Null(settings.MonitorIndex);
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
            SelfUpdateCdnOverride = "https://selfupdate.example.com/pgr/",
            DisplayMode = "borderless",
            ResolutionWidth = 2560,
            ResolutionHeight = 1440,
            VSyncEnabled = false,
            FpsLimitIndex = 4,
            MonitorIndex = 1
        };

        store.SavePresetSettings(PgrRegionDefinition.Global.ProfileName, expected);

        string[] leftoverTmp = Directory.GetFiles(_tempDir, "*.tmp");
        Assert.Empty(leftoverTmp);

        string rawJson = File.ReadAllText(store.SettingsFilePath);
        using (JsonDocument doc = JsonDocument.Parse(rawJson))
        {
            JsonElement globalJson = doc.RootElement.GetProperty("presets").GetProperty("PgrGlobal");
            Assert.Equal("borderless", globalJson.GetProperty("displayMode").GetString());
            Assert.Equal(2560, globalJson.GetProperty("resolutionWidth").GetInt32());
            Assert.Equal(1440, globalJson.GetProperty("resolutionHeight").GetInt32());
            Assert.False(globalJson.GetProperty("vSyncEnabled").GetBoolean());
            Assert.Equal(4, globalJson.GetProperty("fpsLimitIndex").GetInt32());
            Assert.Equal(1, globalJson.GetProperty("monitorIndex").GetInt32());
        }

        var reloadedStore = new PgrPluginSettingsStore(_tempDir);
        PgrPresetUserSettings actual = reloadedStore.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);

        Assert.Equal(expected.CustomLaunchArguments, actual.CustomLaunchArguments);
        Assert.Equal(expected.TokenOverride, actual.TokenOverride);
        Assert.Equal(expected.AppIdOverride, actual.AppIdOverride);
        Assert.Equal(expected.DiscoveryUrlOverride, actual.DiscoveryUrlOverride);
        Assert.Equal(expected.SelfUpdateCdnOverride, actual.SelfUpdateCdnOverride);
        Assert.Equal(expected.DisplayMode, actual.DisplayMode);
        Assert.Equal(expected.ResolutionWidth, actual.ResolutionWidth);
        Assert.Equal(expected.ResolutionHeight, actual.ResolutionHeight);
        Assert.Equal(expected.VSyncEnabled, actual.VSyncEnabled);
        Assert.Equal(expected.FpsLimitIndex, actual.FpsLimitIndex);
        Assert.Equal(expected.MonitorIndex, actual.MonitorIndex);
    }

    [Fact]
    public void PgrPresetUserSettings_Clone_CopiesAllDisplayAndOverrideFieldsIndependently()
    {
        var original = new PgrPresetUserSettings
        {
            CustomLaunchArguments = "-popupwindow",
            TokenOverride = "Tok",
            AppIdOverride = "App",
            DiscoveryUrlOverride = "https://example.com",
            SelfUpdateCdnOverride = "https://cdn.example.com",
            DisplayMode = "exclusive_fullscreen",
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            VSyncEnabled = true,
            FpsLimitIndex = 2,
            MonitorIndex = 0
        };

        PgrPresetUserSettings clone = original.Clone();
        Assert.NotSame(original, clone);
        Assert.Equal(original.CustomLaunchArguments, clone.CustomLaunchArguments);
        Assert.Equal(original.TokenOverride, clone.TokenOverride);
        Assert.Equal(original.AppIdOverride, clone.AppIdOverride);
        Assert.Equal(original.DiscoveryUrlOverride, clone.DiscoveryUrlOverride);
        Assert.Equal(original.SelfUpdateCdnOverride, clone.SelfUpdateCdnOverride);
        Assert.Equal(original.DisplayMode, clone.DisplayMode);
        Assert.Equal(original.ResolutionWidth, clone.ResolutionWidth);
        Assert.Equal(original.ResolutionHeight, clone.ResolutionHeight);
        Assert.Equal(original.VSyncEnabled, clone.VSyncEnabled);
        Assert.Equal(original.FpsLimitIndex, clone.FpsLimitIndex);
        Assert.Equal(original.MonitorIndex, clone.MonitorIndex);

        clone.DisplayMode = "windowed";
        clone.ResolutionWidth = 1280;
        clone.VSyncEnabled = false;
        Assert.Equal("exclusive_fullscreen", original.DisplayMode);
        Assert.Equal(1920, original.ResolutionWidth);
        Assert.True(original.VSyncEnabled);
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
