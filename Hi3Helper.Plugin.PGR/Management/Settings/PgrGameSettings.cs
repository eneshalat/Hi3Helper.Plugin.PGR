using System;
using System.Collections.Generic;
using System.Threading;
using Hi3Helper.Plugin.Core.UI.Settings;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;

namespace Hi3Helper.Plugin.PGR.Management.Settings;

internal sealed class PgrGameSettings
{
    public const string CustomArgumentsKey = "launch.custom_arguments";
    public const string TokenOverrideKey = "api.token_override";
    public const string AppIdOverrideKey = "api.app_id_override";
    public const string DiscoveryUrlOverrideKey = "api.discovery_url_override";

    private readonly PgrPresetConfigBase _preset;
    private readonly Lock _syncLock = new();
    private PgrPresetUserSettings _stagedSettings;
    private bool _hasPendingChanges;

    public PgrGameSettings(PgrPresetConfigBase preset)
    {
        _preset = preset ?? throw new ArgumentNullException(nameof(preset));
        _stagedSettings = _preset.SettingsStore.GetPresetSettings(_preset.Region.ProfileName);
    }

    public GameSettingsPage CreatePage()
    {
        PgrPresetUserSettings snapshot;
        lock (_syncLock)
        {
            if (!_hasPendingChanges)
            {
                _stagedSettings = _preset.SettingsStore.GetPresetSettings(_preset.Region.ProfileName);
            }

            snapshot = _stagedSettings.Clone();
        }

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

        return new GameSettingsPage([launchSection, apiOverrideSection])
        {
            Title = $"{_preset.ZoneFullName} Settings"
        };
    }

    public void SetValue(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        string? normalized = NormalizeOptionalValue(value);

        lock (_syncLock)
        {
            switch (key)
            {
                case CustomArgumentsKey:
                    _stagedSettings.CustomLaunchArguments = normalized;
                    break;

                case TokenOverrideKey:
                    _stagedSettings.TokenOverride = normalized;
                    break;

                case AppIdOverrideKey:
                    _stagedSettings.AppIdOverride = normalized;
                    break;

                case DiscoveryUrlOverrideKey:
                    if (normalized is not null && !IsValidHttpOrHttpsUri(normalized))
                    {
                        throw new ArgumentException(
                            $"Invalid discovery URL override '{value}'. Must be empty or a valid absolute http/https URI.",
                            nameof(value));
                    }

                    _stagedSettings.DiscoveryUrlOverride = normalized;
                    break;

                default:
                    throw new ArgumentException($"Unknown setting key '{key}'.", nameof(key));
            }

            _hasPendingChanges = true;
        }
    }

    public void Apply()
    {
        PgrPresetUserSettings toSave;
        lock (_syncLock)
        {
            PgrPresetUserSettings persisted = _preset.SettingsStore.GetPresetSettings(_preset.Region.ProfileName);
            toSave = _stagedSettings.Clone();
            toSave.SelfUpdateCdnOverride ??= persisted.SelfUpdateCdnOverride;

            _preset.SettingsStore.SavePresetSettings(_preset.Region.ProfileName, toSave);
            _stagedSettings = toSave.Clone();
            _hasPendingChanges = false;
        }

        _preset.InvalidateApiCaches();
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
