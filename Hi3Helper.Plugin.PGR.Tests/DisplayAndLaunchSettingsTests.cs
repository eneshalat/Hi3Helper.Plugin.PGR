using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using Hi3Helper.Plugin.Core.UI.Settings;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Utils;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class DisplayAndLaunchSettingsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsDir;

    public DisplayAndLaunchSettingsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pgr-display-launch-tests-{Guid.NewGuid():N}");
        _settingsDir = Path.Combine(_tempDir, "settings");
        Directory.CreateDirectory(_settingsDir);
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

    private sealed class FakePlayerPrefsStore : IPgrPlayerPrefsStore
    {
        public PgrDisplayRegistrySnapshot SnapshotToReturn { get; set; } = new(null, null, null, null, null, null);
        public int ReadCount { get; private set; }
        public List<PgrDisplayWriteRequest> WrittenRequests { get; } = [];

        public PgrDisplayRegistrySnapshot ReadDisplaySettings()
        {
            ReadCount++;
            return SnapshotToReturn;
        }

        public void WriteDisplaySettings(PgrDisplayWriteRequest request)
        {
            WrittenRequests.Add(new PgrDisplayWriteRequest
            {
                DisplayMode = request.DisplayMode,
                ResolutionWidth = request.ResolutionWidth,
                ResolutionHeight = request.ResolutionHeight,
                VSyncEnabled = request.VSyncEnabled,
                FpsLimitIndex = request.FpsLimitIndex,
                MonitorIndex = request.MonitorIndex
            });
        }
    }

    private static HttpClient CreateNoAutoDecompressHttpClient() =>
        new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None
        });

    private (PgrPluginSettingsStore Store, PgrGlobalPresetConfig Preset, HttpClient HttpClient, PgrGameSettings Settings)
        CreateSettings(
            IPgrPlayerPrefsStore playerPrefsStore,
            Func<bool>? isAnyPgrRunning = null,
            PgrPresetUserSettings? initialPersisted = null)
    {
        var store = new PgrPluginSettingsStore(_settingsDir);
        if (initialPersisted is not null)
        {
            store.SavePresetSettings(PgrRegionDefinition.Global.ProfileName, initialPersisted);
        }

        HttpClient httpClient = CreateNoAutoDecompressHttpClient();
        var preset = new PgrGlobalPresetConfig(store, httpClient);
        var settings = new PgrGameSettings(preset, playerPrefsStore, isAnyPgrRunning ?? (() => false));
        return (store, preset, httpClient, settings);
    }

    private static GameSettingEntry GetEntry(GameSettingsPage page, string key) =>
        page.Sections.SelectMany(s => s.Entries).Single(e => e.Key == key);

    private static string? GetEntryValue(GameSettingsPage page, string key) =>
        GetEntry(page, key).Value;

    #region 1. Registry Read Hydration

    [Fact]
    public void CreatePage_WhenRegistryAndJsonUnset_HydratesToFollowGameWithDefaultCustomDimensions()
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            GameSettingsPage page = settings.CreatePage();

            Assert.Equal("follow_game", GetEntryValue(page, PgrGameSettings.DisplayModeKey));
            Assert.Equal("follow_game", GetEntryValue(page, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal("1920", GetEntryValue(page, PgrGameSettings.CustomWidthKey));
            Assert.Equal("1080", GetEntryValue(page, PgrGameSettings.CustomHeightKey));
            Assert.Equal("follow_game", GetEntryValue(page, PgrGameSettings.VSyncKey));
            Assert.Equal("follow_game", GetEntryValue(page, PgrGameSettings.FpsLimitKey));
            Assert.Equal("follow_game", GetEntryValue(page, PgrGameSettings.MonitorKey));
            IReadOnlyList<GameSettingChoice>? fpsChoices = GetEntry(page, PgrGameSettings.FpsLimitKey).Choices;
            IReadOnlyList<GameSettingChoice>? monitorChoices = GetEntry(page, PgrGameSettings.MonitorKey).Choices;
            Assert.NotNull(fpsChoices);
            Assert.NotNull(monitorChoices);
            Assert.DoesNotContain(fpsChoices, c => c.Value.StartsWith("raw:", StringComparison.Ordinal));
            Assert.DoesNotContain(monitorChoices, c => c.Value.StartsWith("raw:", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(3840, 2160, "3840x2160")]
    [InlineData(2560, 1440, "2560x1440")]
    [InlineData(2560, 1080, "2560x1080")]
    [InlineData(1920, 1080, "1920x1080")]
    [InlineData(1680, 1050, "1680x1050")]
    [InlineData(1600, 900, "1600x900")]
    [InlineData(1280, 720, "1280x720")]
    [InlineData(1024, 768, "1024x768")]
    [InlineData(800, 600, "800x600")]
    public void CreatePage_HydratesStandardRegistryResolutionsToMatchingPreset(
        int width,
        int height,
        string expectedPreset)
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot(null, width, height, null, null, null)
        };
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            GameSettingsPage page = settings.CreatePage();

            Assert.Equal(expectedPreset, GetEntryValue(page, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal(width.ToString(), GetEntryValue(page, PgrGameSettings.CustomWidthKey));
            Assert.Equal(height.ToString(), GetEntryValue(page, PgrGameSettings.CustomHeightKey));
        }
    }

    [Theory]
    [InlineData(1440, 900, "1440", "900")]
    [InlineData(320, 200, "640", "480")]
    [InlineData(5120, 2880, "3840", "2160")]
    public void CreatePage_HydratesCustomAndClampedRegistryResolutions(
        int regWidth,
        int regHeight,
        string expectedWidth,
        string expectedHeight)
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot(null, regWidth, regHeight, null, null, null)
        };
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            GameSettingsPage page = settings.CreatePage();

            Assert.Equal("custom", GetEntryValue(page, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal(expectedWidth, GetEntryValue(page, PgrGameSettings.CustomWidthKey));
            Assert.Equal(expectedHeight, GetEntryValue(page, PgrGameSettings.CustomHeightKey));
        }
    }

    [Theory]
    [InlineData("borderless", true, 0, 0, "borderless", "on", "0", "0")]
    [InlineData("exclusive_fullscreen", false, 4, 3, "exclusive_fullscreen", "off", "4", "3")]
    [InlineData("windowed", null, 2, 1, "windowed", "follow_game", "2", "1")]
    [InlineData(null, null, -1, -2, "follow_game", "follow_game", "follow_game", "follow_game")]
    public void CreatePage_HydratesModeVSyncStandardFpsAndMonitor(
        string? regMode,
        bool? regVSync,
        int? regFps,
        int? regMonitor,
        string expectedMode,
        string expectedVSync,
        string expectedFps,
        string expectedMonitor)
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot(regMode, null, null, regVSync, regFps, regMonitor)
        };
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            GameSettingsPage page = settings.CreatePage();

            Assert.Equal(expectedMode, GetEntryValue(page, PgrGameSettings.DisplayModeKey));
            Assert.Equal(expectedVSync, GetEntryValue(page, PgrGameSettings.VSyncKey));
            Assert.Equal(expectedFps, GetEntryValue(page, PgrGameSettings.FpsLimitKey));
            Assert.Equal(expectedMonitor, GetEntryValue(page, PgrGameSettings.MonitorKey));
        }
    }

    [Theory]
    [InlineData(5, 4, "raw:5", "Custom Registry Value (5)", "raw:4", "Monitor 5 (Index 4)")]
    [InlineData(99, 7, "raw:99", "Custom Registry Value (99)", "raw:7", "Monitor 8 (Index 7)")]
    public void CreatePage_HydratesUnknownFpsAndMonitorIndicesAsRawChoices_AndRoundTripsSerialization(
        int regFps,
        int regMonitor,
        string expectedFpsValue,
        string expectedFpsTitle,
        string expectedMonitorValue,
        string expectedMonitorTitle)
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot(null, null, null, null, regFps, regMonitor)
        };
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            GameSettingsPage page = settings.CreatePage();

            GameSettingEntry fpsEntry = GetEntry(page, PgrGameSettings.FpsLimitKey);
            GameSettingEntry monitorEntry = GetEntry(page, PgrGameSettings.MonitorKey);

            Assert.Equal(expectedFpsValue, fpsEntry.Value);
            Assert.NotNull(fpsEntry.Choices);
            Assert.Contains(fpsEntry.Choices, c => c.Value == expectedFpsValue && c.Title == expectedFpsTitle);

            Assert.Equal(expectedMonitorValue, monitorEntry.Value);
            Assert.NotNull(monitorEntry.Choices);
            Assert.Contains(monitorEntry.Choices, c => c.Value == expectedMonitorValue && c.Title == expectedMonitorTitle);

            string serialized = GameSettingsPageSerializer.Serialize(page);
            GameSettingsPage? roundTripped = GameSettingsPageSerializer.Deserialize(serialized);
            Assert.NotNull(roundTripped);
            Assert.Equal(expectedFpsValue, GetEntryValue(roundTripped, PgrGameSettings.FpsLimitKey));
            Assert.Equal(expectedMonitorValue, GetEntryValue(roundTripped, PgrGameSettings.MonitorKey));
        }
    }

    [Fact]
    public void CreatePage_PrefersPersistedJsonOverRegistry_WhileFallingBackToRegistryForUnsetJsonFields()
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot("windowed", 1280, 720, false, 1, 2)
        };
        var persisted = new PgrPresetUserSettings
        {
            DisplayMode = "borderless",
            FpsLimitIndex = 4
        };

        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(
            fakePrefs,
            initialPersisted: persisted);
        using (preset)
        using (httpClient)
        {
            GameSettingsPage page = settings.CreatePage();

            Assert.Equal("borderless", GetEntryValue(page, PgrGameSettings.DisplayModeKey));
            Assert.Equal("1280x720", GetEntryValue(page, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal("off", GetEntryValue(page, PgrGameSettings.VSyncKey));
            Assert.Equal("4", GetEntryValue(page, PgrGameSettings.FpsLimitKey));
            Assert.Equal("2", GetEntryValue(page, PgrGameSettings.MonitorKey));
        }
    }

    [Fact]
    public void CreatePage_PreservesStagedEditsWhenPendingChangesExist_AndRehydratesAfterApply()
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot("windowed", 1280, 720, false, 1, 0)
        };
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.DisplayModeKey, "borderless");
            fakePrefs.SnapshotToReturn = new PgrDisplayRegistrySnapshot("exclusive_fullscreen", 3840, 2160, true, 4, 1);

            GameSettingsPage stagedPage = settings.CreatePage();
            Assert.Equal("borderless", GetEntryValue(stagedPage, PgrGameSettings.DisplayModeKey));
            Assert.Equal("1280x720", GetEntryValue(stagedPage, PgrGameSettings.ResolutionPresetKey));

            settings.Apply();

            GameSettingsPage rehydratedPage = settings.CreatePage();
            Assert.Equal("borderless", GetEntryValue(rehydratedPage, PgrGameSettings.DisplayModeKey));
            Assert.Equal("3840x2160", GetEntryValue(rehydratedPage, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal("on", GetEntryValue(rehydratedPage, PgrGameSettings.VSyncKey));
            Assert.Equal("4", GetEntryValue(rehydratedPage, PgrGameSettings.FpsLimitKey));
            Assert.Equal("1", GetEntryValue(rehydratedPage, PgrGameSettings.MonitorKey));
        }
    }

    #endregion

    #region 2. Validation Bounds & Choices

    [Theory]
    [InlineData("640", "640")]
    [InlineData("1920", "1920")]
    [InlineData("3840", "3840")]
    [InlineData(" 1280 ", "1280")]
    public void SetValue_CustomWidth_AcceptsValidBounds(string input, string expected)
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "custom");
            settings.SetValue(PgrGameSettings.CustomWidthKey, input);
            Assert.Equal(expected, GetEntryValue(settings.CreatePage(), PgrGameSettings.CustomWidthKey));
        }
    }

    [Theory]
    [InlineData("639")]
    [InlineData("3841")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("1920.5")]
    public void SetValue_CustomWidth_RejectsOutOfRangeOrNonInteger(string invalidWidth)
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            Assert.Throws<ArgumentException>(() => settings.SetValue(PgrGameSettings.CustomWidthKey, invalidWidth));
        }
    }

    [Theory]
    [InlineData("480", "480")]
    [InlineData("1080", "1080")]
    [InlineData("2160", "2160")]
    [InlineData(" 720 ", "720")]
    public void SetValue_CustomHeight_AcceptsValidBounds(string input, string expected)
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "custom");
            settings.SetValue(PgrGameSettings.CustomHeightKey, input);
            Assert.Equal(expected, GetEntryValue(settings.CreatePage(), PgrGameSettings.CustomHeightKey));
        }
    }

    [Theory]
    [InlineData("479")]
    [InlineData("2161")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("xyz")]
    [InlineData("")]
    [InlineData("1080.5")]
    public void SetValue_CustomHeight_RejectsOutOfRangeOrNonInteger(string invalidHeight)
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            Assert.Throws<ArgumentException>(() => settings.SetValue(PgrGameSettings.CustomHeightKey, invalidHeight));
        }
    }

    [Theory]
    [InlineData(PgrGameSettings.DisplayModeKey, "")]
    [InlineData(PgrGameSettings.DisplayModeKey, "fullscreen")]
    [InlineData(PgrGameSettings.DisplayModeKey, "FOLLOW_GAME")]
    [InlineData(PgrGameSettings.ResolutionPresetKey, "")]
    [InlineData(PgrGameSettings.ResolutionPresetKey, "1920x1200")]
    [InlineData(PgrGameSettings.ResolutionPresetKey, "CUSTOM")]
    [InlineData(PgrGameSettings.VSyncKey, "")]
    [InlineData(PgrGameSettings.VSyncKey, "true")]
    [InlineData(PgrGameSettings.VSyncKey, "1")]
    [InlineData(PgrGameSettings.VSyncKey, "ON")]
    [InlineData(PgrGameSettings.FpsLimitKey, "")]
    [InlineData(PgrGameSettings.FpsLimitKey, "-1")]
    [InlineData(PgrGameSettings.FpsLimitKey, "5")]
    [InlineData(PgrGameSettings.FpsLimitKey, "raw:")]
    [InlineData(PgrGameSettings.FpsLimitKey, "raw:-1")]
    [InlineData(PgrGameSettings.FpsLimitKey, "raw:abc")]
    [InlineData(PgrGameSettings.FpsLimitKey, "abc")]
    [InlineData(PgrGameSettings.MonitorKey, "")]
    [InlineData(PgrGameSettings.MonitorKey, "-1")]
    [InlineData(PgrGameSettings.MonitorKey, "4")]
    [InlineData(PgrGameSettings.MonitorKey, "raw:")]
    [InlineData(PgrGameSettings.MonitorKey, "raw:-2")]
    [InlineData(PgrGameSettings.MonitorKey, "raw:foo")]
    public void SetValue_InvalidDisplayChoices_ThrowArgumentException(string key, string invalidValue)
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            Assert.Throws<ArgumentException>(() => settings.SetValue(key, invalidValue));
        }
    }

    [Theory]
    [InlineData("follow_game", "follow_game", "follow_game", "follow_game")]
    [InlineData("raw:0", "0", "raw:2", "2")]
    [InlineData("raw:4", "4", "raw:3", "3")]
    [InlineData(" raw:05 ", "raw:5", " raw:06 ", "raw:6")]
    public void SetValue_FpsAndMonitorRawChoices_NormalizeCorrectly(
        string fpsInput,
        string expectedFps,
        string monitorInput,
        string expectedMonitor)
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.FpsLimitKey, fpsInput);
            settings.SetValue(PgrGameSettings.MonitorKey, monitorInput);

            GameSettingsPage page = settings.CreatePage();
            Assert.Equal(expectedFps, GetEntryValue(page, PgrGameSettings.FpsLimitKey));
            Assert.Equal(expectedMonitor, GetEntryValue(page, PgrGameSettings.MonitorKey));
        }
    }

    [Fact]
    public void SetValue_StandardResolutionPreset_SyncsCustomWidthAndHeightInPage()
    {
        var fakePrefs = new FakePlayerPrefsStore();
        (_, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) = CreateSettings(fakePrefs);
        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "2560x1080");

            GameSettingsPage page = settings.CreatePage();
            Assert.Equal("2560x1080", GetEntryValue(page, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal("2560", GetEntryValue(page, PgrGameSettings.CustomWidthKey));
            Assert.Equal("1080", GetEntryValue(page, PgrGameSettings.CustomHeightKey));
        }
    }

    #endregion

    #region 3. Running-Game Apply() Guard

    [Fact]
    public void Apply_WhenPgrIsRunning_ThrowsWithoutMutatingJsonOrRegistry_AndPreservesPendingEdits()
    {
        bool isRunning = true;
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot("windowed", 1280, 720, false, 2, 0)
        };
        var initial = new PgrPresetUserSettings
        {
            CustomLaunchArguments = "-existing",
            DisplayMode = "windowed"
        };

        (PgrPluginSettingsStore store, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) =
            CreateSettings(fakePrefs, () => isRunning, initial);

        using (preset)
        using (httpClient)
        {
            string beforeJson = File.ReadAllText(store.SettingsFilePath);

            settings.SetValue(PgrGameSettings.DisplayModeKey, "borderless");
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "2560x1440");
            settings.SetValue(PgrGameSettings.FpsLimitKey, "4");
            settings.SetValue(PgrGameSettings.CustomArgumentsKey, "-new-arg");
            settings.SetValue(PgrGameSettings.TokenOverrideKey, "UpdatedToken");

            var ex = Assert.Throws<InvalidOperationException>(() => settings.Apply());
            Assert.Equal(PgrGameSettings.RunningGameApplyBlockedMessage, ex.Message);

            Assert.Empty(fakePrefs.WrittenRequests);
            Assert.Equal(beforeJson, File.ReadAllText(store.SettingsFilePath));

            // Pending edits remain intact on the page until PGR.exe closes.
            GameSettingsPage pendingPage = settings.CreatePage();
            Assert.Equal("borderless", GetEntryValue(pendingPage, PgrGameSettings.DisplayModeKey));
            Assert.Equal("2560x1440", GetEntryValue(pendingPage, PgrGameSettings.ResolutionPresetKey));
            Assert.Equal("4", GetEntryValue(pendingPage, PgrGameSettings.FpsLimitKey));
            Assert.Equal("-new-arg", GetEntryValue(pendingPage, PgrGameSettings.CustomArgumentsKey));
            Assert.Equal("UpdatedToken", GetEntryValue(pendingPage, PgrGameSettings.TokenOverrideKey));

            // Once PGR.exe exits, Apply() commits all preserved edits cleanly.
            isRunning = false;
            settings.Apply();

            PgrDisplayWriteRequest written = Assert.Single(fakePrefs.WrittenRequests);
            Assert.Equal("borderless", written.DisplayMode);
            Assert.Equal(2560, written.ResolutionWidth);
            Assert.Equal(1440, written.ResolutionHeight);
            Assert.Equal(4, written.FpsLimitIndex);

            PgrPresetUserSettings saved = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Equal("borderless", saved.DisplayMode);
            Assert.Equal(2560, saved.ResolutionWidth);
            Assert.Equal(1440, saved.ResolutionHeight);
            Assert.Equal(4, saved.FpsLimitIndex);
            Assert.Equal("-new-arg", saved.CustomLaunchArguments);
            Assert.Equal("UpdatedToken", saved.TokenOverride);
        }
    }

    #endregion

    #region 4. Apply() Write Semantics & Follow-Game Behavior

    [Fact]
    public void Apply_WithExplicitCustomAndRawDisplaySettings_WritesExactRegistryRequestAndJson()
    {
        var fakePrefs = new FakePlayerPrefsStore();
        var initial = new PgrPresetUserSettings
        {
            SelfUpdateCdnOverride = "https://mirror.example.com/pgr/"
        };

        (PgrPluginSettingsStore store, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) =
            CreateSettings(fakePrefs, initialPersisted: initial);

        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.DisplayModeKey, "exclusive_fullscreen");
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "custom");
            settings.SetValue(PgrGameSettings.CustomWidthKey, "1728");
            settings.SetValue(PgrGameSettings.CustomHeightKey, "972");
            settings.SetValue(PgrGameSettings.VSyncKey, "on");
            settings.SetValue(PgrGameSettings.FpsLimitKey, "raw:6");
            settings.SetValue(PgrGameSettings.MonitorKey, "raw:5");

            settings.Apply();

            PgrDisplayWriteRequest written = Assert.Single(fakePrefs.WrittenRequests);
            Assert.True(written.HasAnyChanges);
            Assert.Equal("exclusive_fullscreen", written.DisplayMode);
            Assert.Equal(1728, written.ResolutionWidth);
            Assert.Equal(972, written.ResolutionHeight);
            Assert.True(written.VSyncEnabled);
            Assert.Equal(6, written.FpsLimitIndex);
            Assert.Equal(5, written.MonitorIndex);

            PgrPresetUserSettings persisted = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Equal("exclusive_fullscreen", persisted.DisplayMode);
            Assert.Equal(1728, persisted.ResolutionWidth);
            Assert.Equal(972, persisted.ResolutionHeight);
            Assert.True(persisted.VSyncEnabled);
            Assert.Equal(6, persisted.FpsLimitIndex);
            Assert.Equal(5, persisted.MonitorIndex);
            Assert.Equal("https://mirror.example.com/pgr/", persisted.SelfUpdateCdnOverride);
        }
    }

    [Fact]
    public void Apply_SettingBackToFollowGame_ClearsJsonOverridesAndLeavesRegistryUntouched()
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot("borderless", 1920, 1080, false, 4, 0)
        };
        var initial = new PgrPresetUserSettings
        {
            SelfUpdateCdnOverride = "https://mirror.example.com/pgr/",
            DisplayMode = "borderless",
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            VSyncEnabled = false,
            FpsLimitIndex = 4,
            MonitorIndex = 0
        };

        (PgrPluginSettingsStore store, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) =
            CreateSettings(fakePrefs, initialPersisted: initial);

        using (preset)
        using (httpClient)
        {
            settings.SetValue(PgrGameSettings.DisplayModeKey, "follow_game");
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "follow_game");
            settings.SetValue(PgrGameSettings.VSyncKey, "follow_game");
            settings.SetValue(PgrGameSettings.FpsLimitKey, "follow_game");
            settings.SetValue(PgrGameSettings.MonitorKey, "follow_game");
            settings.Apply();

            PgrDisplayWriteRequest written = Assert.Single(fakePrefs.WrittenRequests);
            Assert.False(written.HasAnyChanges);
            Assert.Null(written.DisplayMode);
            Assert.Null(written.ResolutionWidth);
            Assert.Null(written.ResolutionHeight);
            Assert.Null(written.VSyncEnabled);
            Assert.Null(written.FpsLimitIndex);
            Assert.Null(written.MonitorIndex);

            PgrPresetUserSettings persisted = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Null(persisted.DisplayMode);
            Assert.Null(persisted.ResolutionWidth);
            Assert.Null(persisted.ResolutionHeight);
            Assert.Null(persisted.VSyncEnabled);
            Assert.Null(persisted.FpsLimitIndex);
            Assert.Null(persisted.MonitorIndex);
            Assert.Equal("https://mirror.example.com/pgr/", persisted.SelfUpdateCdnOverride);
        }
    }

    [Fact]
    public void Apply_PartialChange_DoesNotLockUntouchedRegistryValuesIntoJsonOrWriteRequest()
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot("borderless", 1280, 720, true, 2, 1)
        };
        var initial = new PgrPresetUserSettings
        {
            SelfUpdateCdnOverride = "https://mirror.example.com/pgr/"
        };

        (PgrPluginSettingsStore store, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) =
            CreateSettings(fakePrefs, initialPersisted: initial);

        using (preset)
        using (httpClient)
        {
            // Hydrated page reflects live registry values, but only FPS is modified by the user.
            GameSettingsPage page = settings.CreatePage();
            Assert.Equal("borderless", GetEntryValue(page, PgrGameSettings.DisplayModeKey));
            Assert.Equal("1280x720", GetEntryValue(page, PgrGameSettings.ResolutionPresetKey));

            settings.SetValue(PgrGameSettings.FpsLimitKey, "4");
            settings.Apply();

            PgrPresetUserSettings persisted = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Null(persisted.DisplayMode);
            Assert.Null(persisted.ResolutionWidth);
            Assert.Null(persisted.ResolutionHeight);
            Assert.Null(persisted.VSyncEnabled);
            Assert.Equal(4, persisted.FpsLimitIndex);
            Assert.Null(persisted.MonitorIndex);
            Assert.Equal("https://mirror.example.com/pgr/", persisted.SelfUpdateCdnOverride);

            PgrDisplayWriteRequest written = Assert.Single(fakePrefs.WrittenRequests);
            Assert.Null(written.DisplayMode);
            Assert.Null(written.ResolutionWidth);
            Assert.Null(written.ResolutionHeight);
            Assert.Null(written.VSyncEnabled);
            Assert.Equal(4, written.FpsLimitIndex);
            Assert.Null(written.MonitorIndex);
        }
    }

    [Fact]
    public void Apply_CustomDimensionsDirtyWithoutCustomPreset_DoesNotLockResolution_WhileDirtyCustomPresetDoes()
    {
        var fakePrefs = new FakePlayerPrefsStore
        {
            SnapshotToReturn = new PgrDisplayRegistrySnapshot(null, 1440, 900, null, null, null)
        };

        (PgrPluginSettingsStore store, PgrGlobalPresetConfig preset, HttpClient httpClient, PgrGameSettings settings) =
            CreateSettings(fakePrefs);

        using (preset)
        using (httpClient)
        {
            // Hydrated as "custom" from registry 1440x900; changing custom_width commits custom resolution.
            settings.SetValue(PgrGameSettings.CustomWidthKey, "1600");
            settings.Apply();

            PgrPresetUserSettings persistedAfterCustomEdit = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Equal(1600, persistedAfterCustomEdit.ResolutionWidth);
            Assert.Equal(900, persistedAfterCustomEdit.ResolutionHeight);

            // Reset to follow_game and clear registry custom resolution, then touch custom_width while hydrated as follow_game.
            settings.SetValue(PgrGameSettings.ResolutionPresetKey, "follow_game");
            settings.Apply();
            fakePrefs.SnapshotToReturn = new PgrDisplayRegistrySnapshot(null, null, null, null, null, null);

            settings.SetValue(PgrGameSettings.CustomWidthKey, "1280");
            settings.Apply();

            PgrPresetUserSettings persistedAfterFollowGameWidthEdit = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Null(persistedAfterFollowGameWidthEdit.ResolutionWidth);
            Assert.Null(persistedAfterFollowGameWidthEdit.ResolutionHeight);

            // Also verify touching custom_width while hydrated as a standard preset does not lock resolution.
            fakePrefs.SnapshotToReturn = new PgrDisplayRegistrySnapshot(null, 1920, 1080, null, null, null);
            settings.SetValue(PgrGameSettings.CustomWidthKey, "1280");
            settings.Apply();

            PgrPresetUserSettings persistedAfterStandardPresetWidthEdit = store.GetPresetSettings(PgrRegionDefinition.Global.ProfileName);
            Assert.Null(persistedAfterStandardPresetWidthEdit.ResolutionWidth);
            Assert.Null(persistedAfterStandardPresetWidthEdit.ResolutionHeight);
        }
    }

    #endregion

    #region 5. BuildLaunchArguments Precedence & Conflict Deduplication

    [Theory]
    [InlineData("borderless", "-screen-fullscreen 1 -popupwindow")]
    [InlineData("exclusive_fullscreen", "-screen-fullscreen 1 -window-mode exclusive")]
    [InlineData("windowed", "-screen-fullscreen 0")]
    public void BuildLaunchArguments_DisplayMode_EmitsExpectedUnityFlags(string displayMode, string expectedArgs)
    {
        var settings = new PgrPresetUserSettings
        {
            DisplayMode = displayMode
        };

        string result = PgrProcessTracker.BuildLaunchArguments(null, settings, null);
        Assert.Equal(expectedArgs, result);
    }

    [Fact]
    public void BuildLaunchArguments_EnforcesPrecedence_CustomOverDisplayOverCollapse()
    {
        var settings = new PgrPresetUserSettings
        {
            DisplayMode = "borderless",
            ResolutionWidth = 2560,
            ResolutionHeight = 1440,
            MonitorIndex = 1
        };

        string collapseArgs = "-screen-fullscreen 0 -window-mode exclusive -popupwindow -screen-width 800 -screen-height 600 -monitor 0 -krqlv";
        string customArgs = "-popupwindow -screen-width 1920";

        string result = PgrProcessTracker.BuildLaunchArguments(collapseArgs, settings, customArgs);

        // customArgs owns DisplayMode and Resolution groups, so both collapseArgs and Display omit them;
        // Monitor comes from Display (overriding collapse's -monitor 0); -krqlv survives from collapseArgs.
        Assert.Equal("-krqlv -monitor 1 -popupwindow -screen-width 1920", result);
    }

    [Theory]
    [InlineData("-SCREEN-FULLSCREEN=0 -POPUPWINDOW -other", "-other -screen-fullscreen 1 -window-mode exclusive -screen-width 1920 -screen-height 1080 -monitor 0")]
    [InlineData("-Window-Mode=windowed -keep", "-keep -screen-fullscreen 1 -window-mode exclusive -screen-width 1920 -screen-height 1080 -monitor 0")]
    [InlineData("-screen-width=1280 -screen-height 720 -keep", "-keep -screen-fullscreen 1 -window-mode exclusive -screen-width 1920 -screen-height 1080 -monitor 0")]
    [InlineData("-MONITOR=2 -keep", "-keep -screen-fullscreen 1 -window-mode exclusive -screen-width 1920 -screen-height 1080 -monitor 0")]
    public void BuildLaunchArguments_StripsCaseInsensitiveAndEqualsSyntaxConflictsFromCollapse(
        string collapseArgs,
        string expected)
    {
        var settings = new PgrPresetUserSettings
        {
            DisplayMode = "exclusive_fullscreen",
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            MonitorIndex = 0
        };

        string result = PgrProcessTracker.BuildLaunchArguments(collapseArgs, settings, null);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void BuildLaunchArguments_HandlesDisplayResolutionAndMonitorConflictsWithCustomArgs()
    {
        var settings = new PgrPresetUserSettings
        {
            DisplayMode = "windowed",
            ResolutionWidth = 1920,
            ResolutionHeight = 1080,
            MonitorIndex = 2
        };

        string collapseArgs = "-screen-width=800 -screen-height=600 -monitor 0 -silent";
        string customArgs = "-monitor=3";

        string result = PgrProcessTracker.BuildLaunchArguments(collapseArgs, settings, customArgs);
        Assert.Equal("-silent -screen-fullscreen 0 -screen-width 1920 -screen-height 1080 -monitor=3", result);
    }

    [Fact]
    public void BuildLaunchArguments_PreservesQuotedArgumentsAndEscapedQuotes()
    {
        var settings = new PgrPresetUserSettings
        {
            DisplayMode = "borderless",
            ResolutionWidth = 1920,
            ResolutionHeight = 1080
        };

        string collapseArgs = """-logFile "C:\My Games\PGR Logs\player.log" -screen-width 800 -screen-height 600""";
        string customArgs = """-note "hello \"world\" test" -popupwindow""";

        string result = PgrProcessTracker.BuildLaunchArguments(collapseArgs, settings, customArgs);

        Assert.Equal(
            """-logFile "C:\My Games\PGR Logs\player.log" -screen-width 1920 -screen-height 1080 -note "hello \"world\" test" -popupwindow""",
            result);
    }

    [Fact]
    public void BuildLaunchArguments_DoesNotConsumeFollowingFlagWhenConflictFlagLacksValue_AndIgnoresPartialResolution()
    {
        var settings = new PgrPresetUserSettings
        {
            DisplayMode = "windowed",
            ResolutionWidth = 1920,
            ResolutionHeight = null,
            MonitorIndex = null
        };

        // -screen-fullscreen followed immediately by -keepFlag must strip -screen-fullscreen without eating -keepFlag.
        string collapseArgs = "-screen-fullscreen -keepFlag -monitor";
        string customArgs = "-monitor -1";

        string result = PgrProcessTracker.BuildLaunchArguments(collapseArgs, settings, customArgs);
        Assert.Equal("-keepFlag -screen-fullscreen 0 -monitor -1", result);
    }

    #endregion
}
