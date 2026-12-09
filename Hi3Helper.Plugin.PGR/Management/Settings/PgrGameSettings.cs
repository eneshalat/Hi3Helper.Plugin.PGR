using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Hi3Helper.Plugin.Core.UI.Settings;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR.Management.Settings;

internal sealed class PgrGameSettings
{
    public const string DisplayModeKey = "display.mode";
    public const string ResolutionPresetKey = "display.resolution_preset";
    public const string CustomWidthKey = "display.custom_width";
    public const string CustomHeightKey = "display.custom_height";
    public const string VSyncKey = "display.vsync";
    public const string FpsLimitKey = "display.fps_limit";
    public const string MonitorKey = "display.monitor";

    public const string CustomArgumentsKey = "launch.custom_arguments";
    public const string TokenOverrideKey = "api.token_override";
    public const string AppIdOverrideKey = "api.app_id_override";
    public const string DiscoveryUrlOverrideKey = "api.discovery_url_override";

    internal const string FollowGameValue = "follow_game";
    internal const string CustomResolutionValue = "custom";
    internal const string VSyncOnValue = "on";
    internal const string VSyncOffValue = "off";
    internal const string RawValuePrefix = "raw:";

    internal const int MinResolutionWidth = 640;
    internal const int MaxResolutionWidth = 3840;
    internal const int DefaultResolutionWidth = 1920;
    internal const int MinResolutionHeight = 480;
    internal const int MaxResolutionHeight = 2160;
    internal const int DefaultResolutionHeight = 1080;

    internal const int MaxStandardFpsLimitIndex = 4;
    internal const int MaxStandardMonitorIndex = 3;

    internal const string RunningGameApplyBlockedMessage =
        "Cannot apply game settings while PGR.exe is running. Close the game first so Unity does not overwrite PlayerPrefs on exit.";

    private static readonly (string Value, string Title, int Width, int Height)[] StandardResolutionPresets =
    [
        ("3840x2160", "3840x2160", 3840, 2160),
        ("2560x1440", "2560x1440", 2560, 1440),
        ("2560x1080", "2560x1080", 2560, 1080),
        ("1920x1080", "1920x1080", 1920, 1080),
        ("1680x1050", "1680x1050", 1680, 1050),
        ("1600x900", "1600x900", 1600, 900),
        ("1280x720", "1280x720", 1280, 720),
        ("1024x768", "1024x768", 1024, 768),
        ("800x600", "800x600", 800, 600)
    ];

    private static readonly GameSettingChoice[] DisplayModeChoices =
    [
        new(FollowGameValue, "Follow Game"),
        new(PgrWindowsPlayerPrefsStore.DisplayModeBorderless, "Borderless Fullscreen"),
        new(PgrWindowsPlayerPrefsStore.DisplayModeExclusiveFullscreen, "Exclusive Fullscreen"),
        new(PgrWindowsPlayerPrefsStore.DisplayModeWindowed, "Windowed")
    ];

    private static readonly GameSettingChoice[] ResolutionPresetChoices = BuildResolutionPresetChoices();

    private static readonly GameSettingChoice[] VSyncChoices =
    [
        new(FollowGameValue, "Follow Game"),
        new(VSyncOnValue, "On"),
        new(VSyncOffValue, "Off")
    ];

    private static readonly GameSettingChoice[] BaseFpsLimitChoices =
    [
        new(FollowGameValue, "Follow Game"),
        new("0", "30 FPS"),
        new("1", "45 FPS"),
        new("2", "60 FPS"),
        new("3", "90 FPS"),
        new("4", "120 FPS")
    ];

    private static readonly GameSettingChoice[] BaseMonitorChoices =
    [
        new(FollowGameValue, "Follow Game"),
        new("0", "Monitor 1 (Primary)"),
        new("1", "Monitor 2"),
        new("2", "Monitor 3"),
        new("3", "Monitor 4")
    ];

    private readonly PgrPresetConfigBase _preset;
    private readonly IPgrPlayerPrefsStore _playerPrefsStore;
    private readonly Func<bool> _isAnyPgrRunning;
    private readonly Lock _syncLock = new();
    private readonly HashSet<string> _dirtyKeys = new(StringComparer.Ordinal);

    private PgrPresetUserSettings _stagedSettings;
    private string _stagedDisplayMode = FollowGameValue;
    private string _stagedResolutionPreset = FollowGameValue;
    private int _stagedCustomWidth = DefaultResolutionWidth;
    private int _stagedCustomHeight = DefaultResolutionHeight;
    private string _stagedVSync = FollowGameValue;
    private string _stagedFpsLimit = FollowGameValue;
    private string _stagedMonitor = FollowGameValue;
    private bool _hasPendingChanges;

    public PgrGameSettings(PgrPresetConfigBase preset)
        : this(preset, null, null)
    {
    }

    internal PgrGameSettings(
        PgrPresetConfigBase preset,
        IPgrPlayerPrefsStore? playerPrefsStore = null,
        Func<bool>? isAnyPgrRunning = null)
    {
        _preset = preset ?? throw new ArgumentNullException(nameof(preset));
        _playerPrefsStore = playerPrefsStore ?? new PgrWindowsPlayerPrefsStore();
        _isAnyPgrRunning = isAnyPgrRunning ?? PgrProcessTracker.IsAnyPgrProcessRunning;
        _stagedSettings = new PgrPresetUserSettings();
        HydrateFromStoreAndRegistryUnlocked();
    }

    public GameSettingsPage CreatePage()
    {
        PgrPresetUserSettings snapshot;
        string displayMode;
        string resolutionPreset;
        int customWidth;
        int customHeight;
        string vSync;
        string fpsLimit;
        string monitor;

        lock (_syncLock)
        {
            if (!_hasPendingChanges)
            {
                HydrateFromStoreAndRegistryUnlocked();
            }

            snapshot = _stagedSettings.Clone();
            displayMode = _stagedDisplayMode;
            resolutionPreset = _stagedResolutionPreset;
            customWidth = _stagedCustomWidth;
            customHeight = _stagedCustomHeight;
            vSync = _stagedVSync;
            fpsLimit = _stagedFpsLimit;
            monitor = _stagedMonitor;
        }

        IReadOnlyList<GameSettingChoice> fpsChoices = BuildChoicesWithOptionalRaw(
            BaseFpsLimitChoices,
            fpsLimit,
            static raw => $"Custom Registry Value ({raw})");

        IReadOnlyList<GameSettingChoice> monitorChoices = BuildChoicesWithOptionalRaw(
            BaseMonitorChoices,
            monitor,
            static raw => $"Monitor {raw + 1} (Index {raw})");

        var displaySection = new GameSettingsSection(
            "Display & Window",
            new List<GameSettingEntry>
            {
                GameSettingEntry.Choice(
                    DisplayModeKey,
                    "Display Mode",
                    displayMode,
                    DisplayModeChoices,
                    "Window/fullscreen mode written to Unity PlayerPrefs and passed via launch flags unless set to Follow Game."),
                GameSettingEntry.Choice(
                    ResolutionPresetKey,
                    "Resolution Preset",
                    resolutionPreset,
                    ResolutionPresetChoices,
                    "Target game resolution preset. Select Custom to use Custom Width and Custom Height, or Follow Game to leave resolution untouched."),
                GameSettingEntry.Number(
                    CustomWidthKey,
                    "Custom Width",
                    customWidth,
                    MinResolutionWidth,
                    MaxResolutionWidth,
                    1,
                    "Custom horizontal resolution in pixels (640-3840), used when Resolution Preset is set to Custom."),
                GameSettingEntry.Number(
                    CustomHeightKey,
                    "Custom Height",
                    customHeight,
                    MinResolutionHeight,
                    MaxResolutionHeight,
                    1,
                    "Custom vertical resolution in pixels (480-2160), used when Resolution Preset is set to Custom."),
                GameSettingEntry.Choice(
                    VSyncKey,
                    "VSync",
                    vSync,
                    VSyncChoices,
                    "Vertical sync preference written to Unity PlayerPrefs unless set to Follow Game."),
                GameSettingEntry.Choice(
                    FpsLimitKey,
                    "FPS Limit",
                    fpsLimit,
                    fpsChoices,
                    "Frame-rate preset index written to PGR PlayerPrefs (0-4 map to 30/45/60/90/120 FPS)."),
                GameSettingEntry.Choice(
                    MonitorKey,
                    "Target Monitor",
                    monitor,
                    monitorChoices,
                    "Zero-based display index written to UnitySelectMonitor and passed via -monitor unless set to Follow Game.")
            })
        {
            Description =
                "Mostly works: Global and CN share HKCU\\Software\\kurogame\\PGR on Windows; applying changes is blocked while PGR.exe is running so Unity does not overwrite Screenmanager keys on exit; FPS indices 0..4 map to 30/45/60/90/120 FPS; and PGR's XResolutionManager clamps resolutions to (640,480)..(3840,2160)."
        };

        var launchSection = new GameSettingsSection(
            "Launch",
            new List<GameSettingEntry>
            {
                GameSettingEntry.Text(
                    CustomArgumentsKey,
                    "Custom Launch Arguments",
                    snapshot.CustomLaunchArguments ?? string.Empty,
                    "Additional command-line arguments appended when launching PGR.exe.",
                    "-popupwindow -screen-fullscreen 0")
            })
        {
            Description = "Launch behavior overrides for Punishing: Gray Raven."
        };

        var apiOverrideSection = new GameSettingsSection(
            "Kuro API Override",
            new List<GameSettingEntry>
            {
                GameSettingEntry.Text(
                    TokenOverrideKey,
                    "Launcher Token Override",
                    snapshot.TokenOverride ?? string.Empty,
                    "Optional override for the Kuro launcher API token if the built-in token rotates.",
                    _preset.Region.DefaultToken),
                GameSettingEntry.Text(
                    AppIdOverrideKey,
                    "Launcher App ID Override",
                    snapshot.AppIdOverride ?? string.Empty,
                    "Optional override for the Kuro launcher application ID.",
                    _preset.Region.DefaultAppId),
                GameSettingEntry.Text(
                    DiscoveryUrlOverrideKey,
                    "Discovery Host Override",
                    snapshot.DiscoveryUrlOverride ?? string.Empty,
                    "Optional http/https base URL override for Kuro discovery index endpoints.",
                    _preset.Region.DiscoveryHosts.Length > 0 ? _preset.Region.DiscoveryHosts[0] : string.Empty)
            })
        {
            Description = "Per-region Kuro API endpoint and credential overrides."
        };

        return new GameSettingsPage([displaySection, launchSection, apiOverrideSection])
        {
            Title = $"{_preset.ZoneFullName} Settings"
        };
    }

    public void SetValue(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_syncLock)
        {
            if (!_hasPendingChanges)
            {
                HydrateFromStoreAndRegistryUnlocked();
            }

            switch (key)
            {
                case DisplayModeKey:
                    _stagedDisplayMode = ValidateDisplayMode(value);
                    break;

                case ResolutionPresetKey:
                    string validatedPreset = ValidateResolutionPreset(value);
                    _stagedResolutionPreset = validatedPreset;
                    if (TryGetStandardResolution(validatedPreset, out int presetWidth, out int presetHeight))
                    {
                        _stagedCustomWidth = presetWidth;
                        _stagedCustomHeight = presetHeight;
                    }
                    break;

                case CustomWidthKey:
                    _stagedCustomWidth = ParseIntInRange(value, MinResolutionWidth, MaxResolutionWidth, "custom width");
                    break;

                case CustomHeightKey:
                    _stagedCustomHeight = ParseIntInRange(value, MinResolutionHeight, MaxResolutionHeight, "custom height");
                    break;

                case VSyncKey:
                    _stagedVSync = ValidateVSync(value);
                    break;

                case FpsLimitKey:
                    _stagedFpsLimit = NormalizeIndexedOrRawChoice(value, MaxStandardFpsLimitIndex, "FPS limit");
                    break;

                case MonitorKey:
                    _stagedMonitor = NormalizeIndexedOrRawChoice(value, MaxStandardMonitorIndex, "monitor");
                    break;

                case CustomArgumentsKey:
                    _stagedSettings.CustomLaunchArguments = NormalizeOptionalValue(value);
                    break;

                case TokenOverrideKey:
                    _stagedSettings.TokenOverride = NormalizeOptionalValue(value);
                    break;

                case AppIdOverrideKey:
                    _stagedSettings.AppIdOverride = NormalizeOptionalValue(value);
                    break;

                case DiscoveryUrlOverrideKey:
                    string? normalizedUrl = NormalizeOptionalValue(value);
                    if (normalizedUrl is not null && !IsValidHttpOrHttpsUri(normalizedUrl))
                    {
                        throw new ArgumentException(
                            $"Invalid discovery URL override '{value}'. Must be empty or a valid absolute http/https URI.",
                            nameof(value));
                    }

                    _stagedSettings.DiscoveryUrlOverride = normalizedUrl;
                    break;

                default:
                    throw new ArgumentException($"Unknown setting key '{key}'.", nameof(key));
            }

            _dirtyKeys.Add(key);
            _hasPendingChanges = true;
        }
    }

    public void Apply()
    {
        lock (_syncLock)
        {
            if (_isAnyPgrRunning())
            {
                throw new InvalidOperationException(RunningGameApplyBlockedMessage);
            }

            PgrPresetUserSettings persisted = _preset.SettingsStore.GetPresetSettings(_preset.Region.ProfileName);
            PgrPresetUserSettings toSave = persisted.Clone();

            if (_dirtyKeys.Contains(CustomArgumentsKey))
            {
                toSave.CustomLaunchArguments = _stagedSettings.CustomLaunchArguments;
            }

            if (_dirtyKeys.Contains(TokenOverrideKey))
            {
                toSave.TokenOverride = _stagedSettings.TokenOverride;
            }

            if (_dirtyKeys.Contains(AppIdOverrideKey))
            {
                toSave.AppIdOverride = _stagedSettings.AppIdOverride;
            }

            if (_dirtyKeys.Contains(DiscoveryUrlOverrideKey))
            {
                toSave.DiscoveryUrlOverride = _stagedSettings.DiscoveryUrlOverride;
            }

            toSave.SelfUpdateCdnOverride ??= persisted.SelfUpdateCdnOverride;

            if (_dirtyKeys.Contains(DisplayModeKey))
            {
                toSave.DisplayMode = string.Equals(_stagedDisplayMode, FollowGameValue, StringComparison.Ordinal)
                    ? null
                    : _stagedDisplayMode;
            }

            bool isResolutionDirty = _dirtyKeys.Contains(ResolutionPresetKey) ||
                (string.Equals(_stagedResolutionPreset, CustomResolutionValue, StringComparison.Ordinal) &&
                 (_dirtyKeys.Contains(CustomWidthKey) || _dirtyKeys.Contains(CustomHeightKey)));

            if (isResolutionDirty)
            {
                if (string.Equals(_stagedResolutionPreset, FollowGameValue, StringComparison.Ordinal))
                {
                    toSave.ResolutionWidth = null;
                    toSave.ResolutionHeight = null;
                }
                else if (string.Equals(_stagedResolutionPreset, CustomResolutionValue, StringComparison.Ordinal))
                {
                    toSave.ResolutionWidth = _stagedCustomWidth;
                    toSave.ResolutionHeight = _stagedCustomHeight;
                }
                else if (TryGetStandardResolution(_stagedResolutionPreset, out int presetWidth, out int presetHeight))
                {
                    toSave.ResolutionWidth = presetWidth;
                    toSave.ResolutionHeight = presetHeight;
                }
            }

            if (_dirtyKeys.Contains(VSyncKey))
            {
                toSave.VSyncEnabled = _stagedVSync switch
                {
                    VSyncOnValue => true,
                    VSyncOffValue => false,
                    _ => null
                };
            }

            if (_dirtyKeys.Contains(FpsLimitKey))
            {
                toSave.FpsLimitIndex = ParseNullableNonNegativeIndex(_stagedFpsLimit);
            }

            if (_dirtyKeys.Contains(MonitorKey))
            {
                toSave.MonitorIndex = ParseNullableNonNegativeIndex(_stagedMonitor);
            }

            var writeRequest = new PgrDisplayWriteRequest
            {
                DisplayMode = toSave.DisplayMode,
                VSyncEnabled = toSave.VSyncEnabled,
                FpsLimitIndex = toSave.FpsLimitIndex,
                MonitorIndex = toSave.MonitorIndex
            };

            if (toSave.ResolutionWidth is int width && width > 0 &&
                toSave.ResolutionHeight is int height && height > 0)
            {
                writeRequest.ResolutionWidth = width;
                writeRequest.ResolutionHeight = height;
            }

            _preset.SettingsStore.SavePresetSettings(_preset.Region.ProfileName, toSave);
            _playerPrefsStore.WriteDisplaySettings(writeRequest);

            _stagedSettings = toSave.Clone();
            _dirtyKeys.Clear();
            _hasPendingChanges = false;
        }

        _preset.InvalidateApiCaches();
    }

    private void HydrateFromStoreAndRegistryUnlocked()
    {
        PgrPresetUserSettings persisted = _preset.SettingsStore.GetPresetSettings(_preset.Region.ProfileName);
        PgrDisplayRegistrySnapshot registry = _playerPrefsStore.ReadDisplaySettings();

        _stagedSettings = persisted.Clone();
        _stagedDisplayMode = HydrateDisplayMode(persisted.DisplayMode, registry.DisplayMode);

        (int Width, int Height)? effectiveResolution = null;
        if (persisted.ResolutionWidth is int pw && pw > 0 &&
            persisted.ResolutionHeight is int ph && ph > 0)
        {
            effectiveResolution = (pw, ph);
        }
        else if (registry.Width is int rw && rw > 0 &&
                 registry.Height is int rh && rh > 0)
        {
            effectiveResolution = (rw, rh);
        }

        if (effectiveResolution is { Width: int effW, Height: int effH })
        {
            if (TryFindStandardPresetKey(effW, effH, out string? presetKey))
            {
                _stagedResolutionPreset = presetKey;
                _stagedCustomWidth = effW;
                _stagedCustomHeight = effH;
            }
            else
            {
                _stagedResolutionPreset = CustomResolutionValue;
                _stagedCustomWidth = Math.Clamp(effW, MinResolutionWidth, MaxResolutionWidth);
                _stagedCustomHeight = Math.Clamp(effH, MinResolutionHeight, MaxResolutionHeight);
            }
        }
        else
        {
            _stagedResolutionPreset = FollowGameValue;
            _stagedCustomWidth = DefaultResolutionWidth;
            _stagedCustomHeight = DefaultResolutionHeight;
        }

        bool? effectiveVSync = persisted.VSyncEnabled ?? registry.VSyncEnabled;
        _stagedVSync = effectiveVSync switch
        {
            true => VSyncOnValue,
            false => VSyncOffValue,
            null => FollowGameValue
        };

        _stagedFpsLimit = HydrateIndexedOrRaw(persisted.FpsLimitIndex, registry.FpsLimitRaw, MaxStandardFpsLimitIndex);
        _stagedMonitor = HydrateIndexedOrRaw(persisted.MonitorIndex, registry.MonitorIndex, MaxStandardMonitorIndex);
    }

    private static GameSettingChoice[] BuildResolutionPresetChoices()
    {
        var choices = new GameSettingChoice[StandardResolutionPresets.Length + 2];
        choices[0] = new GameSettingChoice(FollowGameValue, "Follow Game");
        for (int i = 0; i < StandardResolutionPresets.Length; i++)
        {
            choices[i + 1] = new GameSettingChoice(
                StandardResolutionPresets[i].Value,
                StandardResolutionPresets[i].Title);
        }

        choices[^1] = new GameSettingChoice(CustomResolutionValue, "Custom (use Width / Height below)");
        return choices;
    }

    private static IReadOnlyList<GameSettingChoice> BuildChoicesWithOptionalRaw(
        GameSettingChoice[] baseChoices,
        string currentValue,
        Func<int, string> rawTitleFormatter)
    {
        if (!currentValue.StartsWith(RawValuePrefix, StringComparison.Ordinal) ||
            !int.TryParse(currentValue.AsSpan(RawValuePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int rawValue))
        {
            return baseChoices;
        }

        var extended = new GameSettingChoice[baseChoices.Length + 1];
        Array.Copy(baseChoices, extended, baseChoices.Length);
        extended[^1] = new GameSettingChoice(currentValue, rawTitleFormatter(rawValue));
        return extended;
    }

    private static string HydrateDisplayMode(string? persistedMode, string? registryMode)
    {
        if (IsValidDisplayMode(persistedMode))
        {
            return persistedMode!;
        }

        if (IsValidDisplayMode(registryMode))
        {
            return registryMode!;
        }

        return FollowGameValue;
    }

    private static string HydrateIndexedOrRaw(int? persistedValue, int? registryValue, int maxStandardIndex)
    {
        int? validPersisted = persistedValue is >= 0 ? persistedValue : null;
        int? validRegistry = registryValue is >= 0 ? registryValue : null;
        int? effective = validPersisted ?? validRegistry;

        if (effective is null)
        {
            return FollowGameValue;
        }

        int value = effective.Value;
        return value <= maxStandardIndex
            ? value.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{RawValuePrefix}{value}");
    }

    private static string ValidateDisplayMode(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (string.Equals(trimmed, FollowGameValue, StringComparison.Ordinal) ||
            IsValidDisplayMode(trimmed))
        {
            return trimmed;
        }

        throw new ArgumentException(
            $"Invalid display mode '{value}'. Expected '{FollowGameValue}', '{PgrWindowsPlayerPrefsStore.DisplayModeBorderless}', '{PgrWindowsPlayerPrefsStore.DisplayModeExclusiveFullscreen}', or '{PgrWindowsPlayerPrefsStore.DisplayModeWindowed}'.",
            nameof(value));
    }

    private static bool IsValidDisplayMode(string? value) =>
        string.Equals(value, PgrWindowsPlayerPrefsStore.DisplayModeBorderless, StringComparison.Ordinal) ||
        string.Equals(value, PgrWindowsPlayerPrefsStore.DisplayModeExclusiveFullscreen, StringComparison.Ordinal) ||
        string.Equals(value, PgrWindowsPlayerPrefsStore.DisplayModeWindowed, StringComparison.Ordinal);

    private static string ValidateResolutionPreset(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (string.Equals(trimmed, FollowGameValue, StringComparison.Ordinal) ||
            string.Equals(trimmed, CustomResolutionValue, StringComparison.Ordinal) ||
            TryGetStandardResolution(trimmed, out _, out _))
        {
            return trimmed;
        }

        throw new ArgumentException(
            $"Invalid resolution preset '{value}'. Expected '{FollowGameValue}', '{CustomResolutionValue}', or a supported WxH preset.",
            nameof(value));
    }

    private static string ValidateVSync(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (string.Equals(trimmed, FollowGameValue, StringComparison.Ordinal) ||
            string.Equals(trimmed, VSyncOnValue, StringComparison.Ordinal) ||
            string.Equals(trimmed, VSyncOffValue, StringComparison.Ordinal))
        {
            return trimmed;
        }

        throw new ArgumentException(
            $"Invalid VSync value '{value}'. Expected '{FollowGameValue}', '{VSyncOnValue}', or '{VSyncOffValue}'.",
            nameof(value));
    }

    private static string NormalizeIndexedOrRawChoice(string? value, int maxStandardIndex, string settingName)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (string.Equals(trimmed, FollowGameValue, StringComparison.Ordinal))
        {
            return FollowGameValue;
        }

        if (trimmed.StartsWith(RawValuePrefix, StringComparison.Ordinal))
        {
            ReadOnlySpan<char> rawSpan = trimmed.AsSpan(RawValuePrefix.Length);
            if (rawSpan.Length > 0 &&
                int.TryParse(rawSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int rawValue) &&
                rawValue >= 0)
            {
                return rawValue <= maxStandardIndex
                    ? rawValue.ToString(CultureInfo.InvariantCulture)
                    : string.Create(CultureInfo.InvariantCulture, $"{RawValuePrefix}{rawValue}");
            }

            throw new ArgumentException(
                $"Invalid {settingName} value '{value}'. Expected '{FollowGameValue}', 0..{maxStandardIndex}, or '{RawValuePrefix}<non-negative-int>'.",
                nameof(value));
        }

        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
            index >= 0 &&
            index <= maxStandardIndex)
        {
            return index.ToString(CultureInfo.InvariantCulture);
        }

        throw new ArgumentException(
            $"Invalid {settingName} value '{value}'. Expected '{FollowGameValue}', 0..{maxStandardIndex}, or '{RawValuePrefix}<non-negative-int>'.",
            nameof(value));
    }

    private static int ParseIntInRange(string? value, int min, int max, string settingName)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
            parsed >= min &&
            parsed <= max)
        {
            return parsed;
        }

        throw new ArgumentException(
            $"Invalid {settingName} '{value}'. Must be an integer between {min} and {max}.",
            nameof(value));
    }

    private static int? ParseNullableNonNegativeIndex(string value)
    {
        if (string.Equals(value, FollowGameValue, StringComparison.Ordinal))
        {
            return null;
        }

        if (value.StartsWith(RawValuePrefix, StringComparison.Ordinal))
        {
            return int.Parse(value.AsSpan(RawValuePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture);
        }

        return int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static bool TryGetStandardResolution(string presetKey, out int width, out int height)
    {
        foreach ((string key, _, int presetW, int presetH) in StandardResolutionPresets)
        {
            if (string.Equals(presetKey, key, StringComparison.Ordinal))
            {
                width = presetW;
                height = presetH;
                return true;
            }
        }

        width = 0;
        height = 0;
        return false;
    }

    private static bool TryFindStandardPresetKey(int width, int height, out string presetKey)
    {
        foreach ((string key, _, int presetW, int presetH) in StandardResolutionPresets)
        {
            if (presetW == width && presetH == height)
            {
                presetKey = key;
                return true;
            }
        }

        presetKey = string.Empty;
        return false;
    }

    private static string? NormalizeOptionalValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }

    private static bool IsValidHttpOrHttpsUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
}
