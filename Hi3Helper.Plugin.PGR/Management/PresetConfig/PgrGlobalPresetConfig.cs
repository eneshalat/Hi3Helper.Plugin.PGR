using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.PGR.Management.Settings;

namespace Hi3Helper.Plugin.PGR.Management.PresetConfig;

[GeneratedComClass]
internal sealed partial class PgrGlobalPresetConfig : PgrPresetConfigBase
{
    public PgrGlobalPresetConfig()
        : this(new PgrPluginSettingsStore())
    {
    }

    internal PgrGlobalPresetConfig(
        PgrPluginSettingsStore settingsStore,
        HttpClient? httpClientOverride = null)
        : base(PgrRegionDefinition.Global, settingsStore, httpClientOverride)
    {
    }
}
