using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;

namespace Hi3Helper.Plugin.PGR.Management.Api;

[GeneratedComClass]
internal partial class PgrLauncherApiNews : LauncherApiNewsBase, IDisposable
{
    private readonly PgrRegionDefinition _region;
    private readonly KuroApiClient _apiClient;
    private readonly Func<HttpClient>? _externalHttpClientProvider;

    private HttpClient? _ownedHttpClient;
    private bool _isInitialized;
    private bool _disposed;
    private long _disposeEpoch;
    private PluginDisposableMemory<LauncherNewsEntry> _newsEntries = PluginDisposableMemory<LauncherNewsEntry>.Empty;
    private PluginDisposableMemory<LauncherCarouselEntry> _carouselEntries = PluginDisposableMemory<LauncherCarouselEntry>.Empty;
    private PluginDisposableMemory<LauncherSocialMediaEntry> _socialMediaEntries = PluginDisposableMemory<LauncherSocialMediaEntry>.Empty;

    public PgrLauncherApiNews(
        PgrRegionDefinition region,
        PgrPluginSettingsStore settingsStore,
        HttpClient? httpClientOverride = null)
        : this(
            region,
            settingsStore,
            httpClientOverride is not null ? () => httpClientOverride : null)
    {
    }

    internal PgrLauncherApiNews(
        PgrRegionDefinition region,
        PgrPluginSettingsStore settingsStore,
        Func<HttpClient>? httpClientProvider)
    {
        _region = region ?? throw new ArgumentNullException(nameof(region));
        ArgumentNullException.ThrowIfNull(settingsStore);

        _externalHttpClientProvider = httpClientProvider;
        if (_externalHttpClientProvider is null)
        {
            _ownedHttpClient = PgrGameManager.CreateDefaultHttpClient();
        }

        _apiClient = new KuroApiClient(GetLiveHttpClient, _region, settingsStore);
    }

    internal bool IsInstanceDisposed
    {
        get
        {
            using (ThisInstanceLock.EnterScope())
            {
                return _disposed;
            }
        }
    }

    internal HttpClient? CurrentHttpClient => IsInstanceDisposed ? null : GetLiveHttpClient();

    protected override HttpClient ApiResponseHttpClient
    {
        get => GetLiveHttpClient();
        set
        {
            using (ThisInstanceLock.EnterScope())
            {
                _ownedHttpClient = value;
            }
        }
    }

    internal Task<int> InitializeAsync(CancellationToken token) => InitAsync(token);

    internal void Revive()
    {
        using (ThisInstanceLock.EnterScope())
        {
            _disposed = false;
            IsDisposed = false;
        }
    }

    internal void InvalidateCache()
    {
        using (ThisInstanceLock.EnterScope())
        {
            ResetStateUnlocked();
        }
    }

    public override void GetNewsEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        using (ThisInstanceLock.EnterScope())
        {
            PgrLauncherApiMedia.ExportMemory(_newsEntries, out handle, out count, out isDisposable, out isAllocated);
        }
    }

    public override void GetCarouselEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        using (ThisInstanceLock.EnterScope())
        {
            PgrLauncherApiMedia.ExportMemory(_carouselEntries, out handle, out count, out isDisposable, out isAllocated);
        }
    }

    public override void GetSocialMediaEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        using (ThisInstanceLock.EnterScope())
        {
            PgrLauncherApiMedia.ExportMemory(_socialMediaEntries, out handle, out count, out isDisposable, out isAllocated);
        }
    }

    public override void Free() => Dispose();

    public override void Dispose()
    {
        using (ThisInstanceLock.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            IsDisposed = true;
            _disposeEpoch++;
            ResetStateUnlocked();

            if (_externalHttpClientProvider is null)
            {
                _ownedHttpClient?.Dispose();
                _ownedHttpClient = null;
            }
        }

        GC.SuppressFinalize(this);
    }

    protected override async Task<int> InitAsync(CancellationToken token)
    {
        long epoch;
        using (ThisInstanceLock.EnterScope())
        {
            _disposed = false;
            IsDisposed = false;
            epoch = _disposeEpoch;
            if (_isInitialized)
            {
                return 0;
            }
        }

        Task<KuroInformationResponse?> infoTask = _apiClient.FetchInformationAsync(token);
        Task<KuroSocialMediaResponse?> socialTask = _apiClient.FetchSocialMediaAsync(token);
        await Task.WhenAll(infoTask, socialTask).ConfigureAwait(false);

        KuroInformationResponse? info = await infoTask.ConfigureAwait(false);
        KuroSocialMediaResponse? social = await socialTask.ConfigureAwait(false);

        using (ThisInstanceLock.EnterScope())
        {
            if (_disposeEpoch != epoch)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            PluginDisposableMemory<LauncherNewsEntry> nextNews = AllocateNewsEntries(info?.Guidance);
            PluginDisposableMemory<LauncherCarouselEntry> nextCarousel;
            PluginDisposableMemory<LauncherSocialMediaEntry> nextSocial;

            try
            {
                nextCarousel = AllocateCarouselEntries(info?.Slideshow);
            }
            catch
            {
                PgrLauncherApiMedia.FreeDisposableMemory(ref nextNews);
                throw;
            }

            try
            {
                nextSocial = AllocateSocialMediaEntries(social, _region.SocialLinks);
            }
            catch
            {
                PgrLauncherApiMedia.FreeDisposableMemory(ref nextNews);
                PgrLauncherApiMedia.FreeDisposableMemory(ref nextCarousel);
                throw;
            }

            FreeAllEntriesUnlocked();

            _newsEntries = nextNews;
            _carouselEntries = nextCarousel;
            _socialMediaEntries = nextSocial;
            _isInitialized = true;
        }

        return 0;
    }

    private static PluginDisposableMemory<LauncherNewsEntry> AllocateNewsEntries(KuroGuidanceInfo? guidance)
    {
        if (guidance is null)
        {
            return PluginDisposableMemory<LauncherNewsEntry>.Empty;
        }

        var collected = new List<(string Title, string Description, string Url, string PostDate, LauncherNewsEntryType Type)>();
        AppendGuidanceSection(collected, guidance.Activity, LauncherNewsEntryType.Event);
        AppendGuidanceSection(collected, guidance.Notice, LauncherNewsEntryType.Notice);
        AppendGuidanceSection(collected, guidance.News, LauncherNewsEntryType.Info);

        if (collected.Count == 0)
        {
            return PluginDisposableMemory<LauncherNewsEntry>.Empty;
        }

        PluginDisposableMemory<LauncherNewsEntry> memory =
            PluginDisposableMemory<LauncherNewsEntry>.Alloc(collected.Count, isZeroed: true, isDisposable: false);
        try
        {
            for (int i = 0; i < collected.Count; i++)
            {
                (string title, string description, string url, string postDate, LauncherNewsEntryType type) = collected[i];
                memory[i].Write(title, description, url, postDate, type);
            }

            return memory;
        }
        catch
        {
            PgrLauncherApiMedia.FreeDisposableMemory(ref memory);
            throw;
        }
    }

    private static void AppendGuidanceSection(
        List<(string Title, string Description, string Url, string PostDate, LauncherNewsEntryType Type)> destination,
        KuroGuidanceSection? section,
        LauncherNewsEntryType entryType)
    {
        if (section?.Contents is null || section.Contents.Length == 0)
        {
            return;
        }

        string sectionDescription = section.Desc?.Trim() ?? string.Empty;
        foreach (KuroNewsItem? item in section.Contents)
        {
            if (item is null)
            {
                continue;
            }

            string title = item.Content?.Trim() ?? string.Empty;
            string url = item.JumpUrl?.Trim() ?? string.Empty;
            if (title.Length == 0 && url.Length == 0)
            {
                continue;
            }

            string postDate = item.Time?.Trim() ?? string.Empty;
            string description = title.Length > 0 ? title : sectionDescription;
            destination.Add((title, description, url, postDate, entryType));
        }
    }

    private static PluginDisposableMemory<LauncherCarouselEntry> AllocateCarouselEntries(KuroSlideshowItem[]? slideshow)
    {
        if (slideshow is null || slideshow.Length == 0)
        {
            return PluginDisposableMemory<LauncherCarouselEntry>.Empty;
        }

        var collected = new List<(string Description, string ImageUrl, string ClickUrl)>(slideshow.Length);
        foreach (KuroSlideshowItem? item in slideshow)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Url))
            {
                continue;
            }

            string description = item.CarouselNotes?.Trim() ?? string.Empty;
            string imageUrl = item.Url.Trim();
            string clickUrl = item.JumpUrl?.Trim() ?? string.Empty;
            collected.Add((description, imageUrl, clickUrl));
        }

        if (collected.Count == 0)
        {
            return PluginDisposableMemory<LauncherCarouselEntry>.Empty;
        }

        PluginDisposableMemory<LauncherCarouselEntry> memory =
            PluginDisposableMemory<LauncherCarouselEntry>.Alloc(collected.Count, isZeroed: true, isDisposable: false);
        try
        {
            for (int i = 0; i < collected.Count; i++)
            {
                (string description, string imageUrl, string clickUrl) = collected[i];
                memory[i].Write(description, imageUrl, clickUrl);
            }

            return memory;
        }
        catch
        {
            PgrLauncherApiMedia.FreeDisposableMemory(ref memory);
            throw;
        }
    }

    private static PluginDisposableMemory<LauncherSocialMediaEntry> AllocateSocialMediaEntries(
        KuroSocialMediaResponse? socialResponse,
        (string Name, string Url)[] fallbackSocialLinks)
    {
        if (socialResponse?.Data is { Length: > 0 } apiItems)
        {
            var apiCollected = new List<(string IconUrl, string Name, string? ClickUrl, string? QrUrl, string? QrDesc)>(apiItems.Length);
            foreach (KuroSocialMediaItem? item in apiItems)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Icon))
                {
                    continue;
                }

                string? clickUrl = string.IsNullOrWhiteSpace(item.IconJumpUrl) ? null : item.IconJumpUrl.Trim();
                string? qrUrl = string.IsNullOrWhiteSpace(item.QrCode?.QrCodeUrl) ? null : item.QrCode.QrCodeUrl.Trim();
                if (clickUrl is null && qrUrl is null)
                {
                    continue;
                }

                string name = item.Name?.Trim() ?? string.Empty;
                string? qrDesc = string.IsNullOrWhiteSpace(item.QrCode?.QrCodeExplain) ? null : item.QrCode.QrCodeExplain.Trim();
                apiCollected.Add((item.Icon.Trim(), name, clickUrl, qrUrl, qrDesc));
            }

            if (apiCollected.Count > 0)
            {
                PluginDisposableMemory<LauncherSocialMediaEntry> apiMemory =
                    PluginDisposableMemory<LauncherSocialMediaEntry>.Alloc(apiCollected.Count, isZeroed: true, isDisposable: false);
                try
                {
                    for (int i = 0; i < apiCollected.Count; i++)
                    {
                        (string iconUrl, string name, string? clickUrl, string? qrUrl, string? qrDesc) = apiCollected[i];
                        apiMemory[i].WriteIcon(iconUrl);
                        apiMemory[i].WriteDescription(name);
                        if (clickUrl is not null)
                        {
                            apiMemory[i].WriteClickUrl(clickUrl);
                        }

                        if (qrUrl is not null)
                        {
                            apiMemory[i].WriteQrImage(qrUrl);
                        }

                        if (qrDesc is not null)
                        {
                            apiMemory[i].WriteQrImageDescription(qrDesc);
                        }
                    }

                    return apiMemory;
                }
                catch
                {
                    PgrLauncherApiMedia.FreeDisposableMemory(ref apiMemory);
                    throw;
                }
            }
        }

        if (fallbackSocialLinks.Length == 0)
        {
            return PluginDisposableMemory<LauncherSocialMediaEntry>.Empty;
        }

        var collected = new List<(string Name, string Url)>(fallbackSocialLinks.Length);
        foreach ((string name, string url) in fallbackSocialLinks)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            collected.Add((name.Trim(), url.Trim()));
        }

        if (collected.Count == 0)
        {
            return PluginDisposableMemory<LauncherSocialMediaEntry>.Empty;
        }

        PluginDisposableMemory<LauncherSocialMediaEntry> memory =
            PluginDisposableMemory<LauncherSocialMediaEntry>.Alloc(collected.Count, isZeroed: true, isDisposable: false);
        try
        {
            for (int i = 0; i < collected.Count; i++)
            {
                (string name, string url) = collected[i];
                memory[i].WriteDescription(name);
                memory[i].WriteClickUrl(url);
            }

            return memory;
        }
        catch
        {
            PgrLauncherApiMedia.FreeDisposableMemory(ref memory);
            throw;
        }
    }

    private HttpClient GetLiveHttpClient()
    {
        if (_externalHttpClientProvider is not null)
        {
            using (ThisInstanceLock.EnterScope())
            {
                _disposed = false;
                IsDisposed = false;
            }

            // Invoke provider outside ThisInstanceLock to avoid ChildLock -> PresetLock deadlock.
            return _externalHttpClientProvider();
        }

        using (ThisInstanceLock.EnterScope())
        {
            _disposed = false;
            IsDisposed = false;
            return _ownedHttpClient ??= PgrGameManager.CreateDefaultHttpClient();
        }
    }

    private void ResetStateUnlocked()
    {
        _isInitialized = false;
        FreeAllEntriesUnlocked();
    }

    private void FreeAllEntriesUnlocked()
    {
        PgrLauncherApiMedia.FreeDisposableMemory(ref _newsEntries);
        PgrLauncherApiMedia.FreeDisposableMemory(ref _carouselEntries);
        PgrLauncherApiMedia.FreeDisposableMemory(ref _socialMediaEntries);
    }
}
