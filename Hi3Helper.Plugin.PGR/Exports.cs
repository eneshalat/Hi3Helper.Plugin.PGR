using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;

namespace Hi3Helper.Plugin.PGR;

public partial class Exports : SharedStaticV1Ext<Exports>
{
    static Exports() =>
        Load<PgrPlugin>(!RuntimeFeature.IsDynamicCodeCompiled ? new GameVersion(0, 2, 0, 0) : default);

    [UnmanagedCallersOnly(EntryPoint = "TryGetApiExport", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int TryGetApiExport(char* exportName, void** delegateP) =>
        TryGetApiExportPointer(exportName, delegateP);

    internal static PgrPresetConfigBase? TryGetPgrPreset(IPluginPresetConfig? presetConfig) =>
        presetConfig as PgrPresetConfigBase;

    internal static string? TryGetInstallDirectory(GameManagerExtension.RunGameFromGameManagerContext context)
    {
        IGameManager? gameManager = context.GameManager;
        if (gameManager is null && context.PresetConfig is PgrPresetConfigBase pgrPreset)
        {
            gameManager = pgrPreset.GameManager;
        }

        if (gameManager is null)
        {
            return null;
        }

        gameManager.GetGamePath(out string? gamePath);
        return string.IsNullOrWhiteSpace(gamePath) ? null : gamePath.Trim();
    }
}
