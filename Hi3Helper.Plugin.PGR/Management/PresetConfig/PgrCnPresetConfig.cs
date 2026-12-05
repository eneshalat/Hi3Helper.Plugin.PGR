using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.PGR.Management.Settings;

namespace Hi3Helper.Plugin.PGR.Management.PresetConfig;

[GeneratedComClass]
internal sealed partial class PgrCnPresetConfig : PgrPresetConfigBase
{
    public PgrCnPresetConfig()
        : this(new PgrPluginSettingsStore())
    {
    }

    internal PgrCnPresetConfig(
        PgrPluginSettingsStore settingsStore,
        HttpClient? httpClientOverride = null)
        : base(PgrRegionDefinition.CnOfficial, settingsStore, httpClientOverride)
    {
    }
}
