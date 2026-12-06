using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.Core.Update;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR;

[GeneratedComClass]
public partial class PgrPlugin : PluginBase, IDisposable
{
    private static readonly unsafe DateTime* CreationDatePtr = AllocateCreationDate();

    private readonly PgrPluginSettingsStore _settingsStore;
    private readonly PluginPresetConfigBase[] _presets;
    private PgrPluginSelfUpdate? _selfUpdaterInstance;
    private string? _pluginAppIconBase64;
    private string? _notificationPosterBase64;
    private int _disposed;

    public PgrPlugin()
    {
        _settingsStore = new PgrPluginSettingsStore();
        _presets =
        [
            new PgrGlobalPresetConfig(_settingsStore),
            new PgrCnPresetConfig(_settingsStore)
        ];
    }

    public override void GetPluginName(out string result) =>
        result = "Punishing: Gray Raven Plugin";

    public override void GetPluginDescription(out string result) =>
        result = "A plugin for Punishing: Gray Raven in Collapse Launcher";

    public override void GetPluginAuthor(out string result) =>
        result = "Collapse Project Team, Community";

    public override unsafe void GetPluginCreationDate(out DateTime* result) =>
        result = CreationDatePtr;

    public override void GetPluginAppIconUrl(out string result) =>
        result = _pluginAppIconBase64 ??= PgrAssets.GetPluginAppIconBase64();

    public override void GetNotificationPosterUrl(out string result) =>
        result = _notificationPosterBase64 ??= PgrAssets.GetNotificationPosterBase64();

    public override void GetPresetConfigCount(out int count) =>
        count = _presets.Length;

    public override void GetPresetConfig(int index, out IPluginPresetConfig result)
    {
        if ((uint)index >= (uint)_presets.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Preset config index is out of range.");
        }

        using (ThisInstanceLock.EnterScope())
        {
            IsDisposed = false;
            System.Threading.Volatile.Write(ref _disposed, 0);
        }

        result = _presets[index];
    }

    public override void GetPluginSelfUpdater(out IPluginSelfUpdate selfUpdate)
    {
        using (ThisInstanceLock.EnterScope())
        {
            IsDisposed = false;
            System.Threading.Volatile.Write(ref _disposed, 0);
            if (_selfUpdaterInstance is null || _selfUpdaterInstance.IsInstanceDisposed)
            {
                _selfUpdaterInstance = new PgrPluginSelfUpdate(_settingsStore);
            }

            selfUpdate = _selfUpdaterInstance;
        }
    }

    public override void Dispose()
    {
        using (ThisInstanceLock.EnterScope())
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _selfUpdaterInstance?.Free();
            _selfUpdaterInstance = null;
        }

        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private static unsafe DateTime* AllocateCreationDate()
    {
        // RuntimeHelpers.AllocateTypeAssociatedMemory yields immovable unmanaged storage tied to the type lifetime.
        DateTime* ptr = (DateTime*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PgrPlugin), sizeof(DateTime));
        *ptr = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
        return ptr;
    }
}
