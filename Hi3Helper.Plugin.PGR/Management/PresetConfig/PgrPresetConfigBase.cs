using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR.Management.PresetConfig;

[GeneratedComClass]
internal abstract partial class PgrPresetConfigBase : PluginPresetConfigBase, IDisposable
{
    private readonly List<string> _supportedLanguages;
    private readonly PgrGameManager _typedGameManager;
    private readonly PgrLauncherApiMedia _typedLauncherApiMedia;
    private readonly PgrLauncherApiNews _typedLauncherApiNews;

    private ILauncherApiMedia? _launcherApiMedia;
    private ILauncherApiNews? _launcherApiNews;
    private IGameManager? _gameManager;
    private IGameInstaller? _gameInstaller;

    protected PgrPresetConfigBase(
        PgrRegionDefinition region,
        PgrPluginSettingsStore settingsStore,
        HttpClient? httpClientOverride = null)
    {
        Region = region ?? throw new ArgumentNullException(nameof(region));
        SettingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));

        _supportedLanguages = new List<string>(region.SupportedLanguages);
        _typedLauncherApiMedia = new PgrLauncherApiMedia(region, settingsStore, httpClientOverride);
        _typedLauncherApiNews = new PgrLauncherApiNews(region, settingsStore, httpClientOverride);
        _typedGameManager = new PgrGameManager(region, settingsStore, httpClientOverride);

        _launcherApiMedia = _typedLauncherApiMedia;
        _launcherApiNews = _typedLauncherApiNews;
        _gameManager = _typedGameManager;
        _gameInstaller = new PgrGameInstaller(_typedGameManager, httpClientOverride);
    }

    internal PgrRegionDefinition Region { get; }

    internal PgrPluginSettingsStore SettingsStore { get; }

    internal PgrGameManager PgrGameManager => _typedGameManager;

    public override string GameName => "Punishing: Gray Raven";

    public override string GameExecutableName => "PGR.exe";

    public override string GameAppDataPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low",
        "kurogame",
        "PGR");

    public override string GameLogFileName => "Player.log";

    public override string GameVendorName => "Kuro Games";

    public override string GameRegistryKeyName => "PGR";

    public override string ProfileName => Region.ProfileName;

    public override string ZoneDescription => Region.ZoneDescription;

    public override string ZoneName => Region.ZoneName;

    public override string ZoneFullName => Region.ZoneFullName;

    public override string ZoneLogoUrl => PgrAssets.GetEmbeddedIconDataUri();

    public override string ZonePosterUrl => string.Empty;

    public override string ZoneHomePageUrl => Region.ZoneHomePageUrl;

    public override GameReleaseChannel ReleaseChannel => GameReleaseChannel.Public;

    public override string GameMainLanguage => Region.Language;

    public override string LauncherGameDirectoryName => Region.LauncherGameDirectoryName;

    public override List<string> SupportedLanguages => _supportedLanguages;

    public override ILauncherApiMedia? LauncherApiMedia
    {
        get => _launcherApiMedia;
        set => _launcherApiMedia = value;
    }

    public override ILauncherApiNews? LauncherApiNews
    {
        get => _launcherApiNews;
        set => _launcherApiNews = value;
    }

    public override IGameManager? GameManager
    {
        get => _gameManager;
        set => _gameManager = value;
    }

    public override IGameInstaller? GameInstaller
    {
        get => _gameInstaller;
        set => _gameInstaller = value;
    }

    internal void InvalidateApiCaches()
    {
        _typedGameManager.InvalidateCache();
        _typedLauncherApiMedia.InvalidateCache();
        _typedLauncherApiNews.InvalidateCache();
    }

    public override void Dispose()
    {
        using (ThisInstanceLock.EnterScope())
        {
            if (IsDisposed)
            {
                return;
            }

            _gameInstaller?.Free();
            _gameInstaller = null;
        }

        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
