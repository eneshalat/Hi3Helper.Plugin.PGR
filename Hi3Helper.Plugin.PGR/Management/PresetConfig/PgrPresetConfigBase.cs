using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly HttpClient? _httpClientOverride;

    private HttpClient? _sharedApiHttpClient;
    private PgrGameManager? _typedGameManager;
    private PgrLauncherApiMedia? _typedLauncherApiMedia;
    private PgrLauncherApiNews? _typedLauncherApiNews;
    private PgrGameInstaller? _typedGameInstaller;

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
        _httpClientOverride = httpClientOverride;

        _supportedLanguages = new List<string>(region.SupportedLanguages);
    }

    internal PgrRegionDefinition Region { get; }

    internal PgrPluginSettingsStore SettingsStore { get; }

    internal PgrGameManager PgrGameManager
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return EnsureGameManagerUnlocked();
            }
        }
    }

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

    public override string ZoneLogoUrl => PgrAssets.OfficialAppIconUrl;

    public override string ZonePosterUrl => PgrAssets.OfficialPosterUrl;

    public override string ZoneHomePageUrl => Region.ZoneHomePageUrl;

    public override GameReleaseChannel ReleaseChannel => GameReleaseChannel.OpenBeta;

    public override string GameMainLanguage => Region.Language;

    public override string LauncherGameDirectoryName => Region.LauncherGameDirectoryName;

    public override List<string> SupportedLanguages => _supportedLanguages;

    public override ILauncherApiMedia? LauncherApiMedia
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return EnsureLauncherApiMediaUnlocked();
            }
        }
        set
        {
            using (ThisInstanceLock.EnterScope())
            {
                _launcherApiMedia = value;
                _typedLauncherApiMedia = value as PgrLauncherApiMedia;
            }
        }
    }

    public override ILauncherApiNews? LauncherApiNews
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return EnsureLauncherApiNewsUnlocked();
            }
        }
        set
        {
            using (ThisInstanceLock.EnterScope())
            {
                _launcherApiNews = value;
                _typedLauncherApiNews = value as PgrLauncherApiNews;
            }
        }
    }

    public override IGameManager? GameManager
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return EnsureGameManagerUnlocked();
            }
        }
        set
        {
            using (ThisInstanceLock.EnterScope())
            {
                _gameManager = value;
                _typedGameManager = value as PgrGameManager;
            }
        }
    }

    public override IGameInstaller? GameInstaller
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return EnsureGameInstallerUnlocked();
            }
        }
        set
        {
            using (ThisInstanceLock.EnterScope())
            {
                _gameInstaller = value;
                _typedGameInstaller = value as PgrGameInstaller;
            }
        }
    }

    internal Task<int> InitializeAsync(CancellationToken token) => InitAsync(token);

    protected override Task<int> InitAsync(CancellationToken token)
    {
        using (ThisInstanceLock.EnterScope())
        {
            IsDisposed = false;
        }

        return Task.FromResult(0);
    }

    internal void InvalidateApiCaches()
    {
        using (ThisInstanceLock.EnterScope())
        {
            if (_typedGameManager is { IsInstanceDisposed: false } gm)
            {
                gm.InvalidateCache();
            }

            if (_typedLauncherApiMedia is { IsInstanceDisposed: false } media)
            {
                media.InvalidateCache();
            }

            if (_typedLauncherApiNews is { IsInstanceDisposed: false } news)
            {
                news.InvalidateCache();
            }

            if (_typedGameInstaller is { IsInstanceDisposed: false } installer)
            {
                installer.InvalidateResourceCache();
            }
        }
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
            _launcherApiMedia?.Free();
            _launcherApiNews?.Free();
            _gameManager?.Free();

            _sharedApiHttpClient?.Dispose();
            _sharedApiHttpClient = null;

            IsDisposed = true;
        }

        GC.SuppressFinalize(this);
    }

    internal HttpClient GetOrCreateSharedApiHttpClient()
    {
        using (ThisInstanceLock.EnterScope())
        {
            IsDisposed = false;
            return GetOrCreateSharedApiHttpClientUnlocked();
        }
    }

    private HttpClient GetOrCreateSharedApiHttpClientUnlocked() =>
        _httpClientOverride ?? (_sharedApiHttpClient ??= PgrGameManager.CreateDefaultHttpClient());

    private ILauncherApiMedia EnsureLauncherApiMediaUnlocked()
    {
        IsDisposed = false;
        if (_launcherApiMedia is null)
        {
            _typedLauncherApiMedia = new PgrLauncherApiMedia(Region, SettingsStore, GetOrCreateSharedApiHttpClient);
            _launcherApiMedia = _typedLauncherApiMedia;
        }
        else if (_launcherApiMedia is PgrLauncherApiMedia media && media.IsInstanceDisposed)
        {
            media.Revive();
        }

        return _launcherApiMedia;
    }

    private ILauncherApiNews EnsureLauncherApiNewsUnlocked()
    {
        IsDisposed = false;
        if (_launcherApiNews is null)
        {
            _typedLauncherApiNews = new PgrLauncherApiNews(Region, SettingsStore, GetOrCreateSharedApiHttpClient);
            _launcherApiNews = _typedLauncherApiNews;
        }
        else if (_launcherApiNews is PgrLauncherApiNews news && news.IsInstanceDisposed)
        {
            news.Revive();
        }

        return _launcherApiNews;
    }

    private PgrGameManager EnsureGameManagerUnlocked()
    {
        IsDisposed = false;
        if (_gameManager is null)
        {
            _typedGameManager = new PgrGameManager(Region, SettingsStore, GetOrCreateSharedApiHttpClient);
            _gameManager = _typedGameManager;
            return _typedGameManager;
        }

        if (_gameManager is PgrGameManager gm && gm.IsInstanceDisposed)
        {
            gm.Revive();
        }

        return _typedGameManager ??= new PgrGameManager(Region, SettingsStore, GetOrCreateSharedApiHttpClient);
    }

    private IGameInstaller EnsureGameInstallerUnlocked()
    {
        IsDisposed = false;
        PgrGameManager manager = EnsureGameManagerUnlocked();
        if (_gameInstaller is null ||
            (_gameInstaller is PgrGameInstaller inst && !ReferenceEquals(inst.GameManagerInstance, manager)))
        {
            if (_gameInstaller is PgrGameInstaller stale && !stale.IsInstanceDisposed)
            {
                stale.Free();
            }

            _typedGameInstaller = new PgrGameInstaller(manager, _httpClientOverride);
            _gameInstaller = _typedGameInstaller;
        }
        else if (_gameInstaller is PgrGameInstaller existing && existing.IsInstanceDisposed)
        {
            existing.Revive();
        }

        return _gameInstaller;
    }
}
