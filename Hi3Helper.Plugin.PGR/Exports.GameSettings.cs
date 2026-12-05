using System;
using System.Runtime.CompilerServices;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.Core.UI.Settings;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;

namespace Hi3Helper.Plugin.PGR;

public partial class Exports
{
    private static readonly ConditionalWeakTable<PgrPresetConfigBase, PgrGameSettings> PresetSettingsTable = new();

    protected override GameSettingsPage GetGameSettingsPageCore(IPluginPresetConfig presetConfig) =>
        GetOrCreatePresetSettings(presetConfig).CreatePage();

    protected override void SetGameSettingValueCore(IPluginPresetConfig presetConfig, string key, string value) =>
        GetOrCreatePresetSettings(presetConfig).SetValue(key, value);

    protected override void ApplyGameSettingsCore(IPluginPresetConfig presetConfig) =>
        GetOrCreatePresetSettings(presetConfig).Apply();

    private static PgrGameSettings GetOrCreatePresetSettings(IPluginPresetConfig presetConfig)
    {
        ArgumentNullException.ThrowIfNull(presetConfig);

        if (presetConfig is not PgrPresetConfigBase pgrPreset)
        {
            throw new ArgumentException(
                $"Preset config '{presetConfig.GetType().FullName}' is not a PgrPresetConfigBase.",
                nameof(presetConfig));
        }

        return PresetSettingsTable.GetValue(pgrPreset, static preset => new PgrGameSettings(preset));
    }
}
