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
    private NewsItemData[] _newsItems = [];
    private CarouselItemData[] _carouselItems = [];
    private SocialMediaItemData[] _socialMediaItems = [];

    private delegate void EntryPopulator<TItem, TEntry>(Span<TEntry> span, TItem[] items)
        where TEntry : unmanaged;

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
        NewsItemData[] items;
        using (ThisInstanceLock.EnterScope())
        {
            items = _newsItems;
        }

        ExportEntries<NewsItemData, LauncherNewsEntry>(
            items,
            static (span, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    NewsItemData item = source[i];
                    span[i].Write(item.Title, item.Description, item.Url, item.PostDate, item.Type);
                }
            },
            out handle,
            out count,
            out isDisposable,
            out isAllocated);
    }

    public override void GetCarouselEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        CarouselItemData[] items;
        using (ThisInstanceLock.EnterScope())
        {
            items = _carouselItems;
        }

        ExportEntries<CarouselItemData, LauncherCarouselEntry>(
            items,
            static (span, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    CarouselItemData item = source[i];
                    span[i].Write(item.Description, item.ImageUrl, item.ClickUrl);
                }
            },
            out handle,
            out count,
            out isDisposable,
            out isAllocated);
    }

    public override void GetSocialMediaEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        SocialMediaItemData[] items;
        using (ThisInstanceLock.EnterScope())
        {
            items = _socialMediaItems;
        }

        ExportEntries<SocialMediaItemData, LauncherSocialMediaEntry>(
            items,
            static (span, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    SocialMediaItemData item = source[i];
                    if (item.IconUrl is not null)
                    {
                        span[i].WriteIcon(item.IconUrl);
                    }

                    span[i].WriteDescription(item.Name);
                    if (item.ClickUrl is not null)
                    {
                        span[i].WriteClickUrl(item.ClickUrl);
                    }

                    if (item.QrUrl is not null)
                    {
                        span[i].WriteQrImage(item.QrUrl);
                    }

                    if (item.QrDesc is not null)
                    {
                        span[i].WriteQrImageDescription(item.QrDesc);
                    }
                }
            },
            out handle,
            out count,
            out isDisposable,
            out isAllocated);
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

        NewsItemData[] nextNews = CollectNewsItems(info?.Guidance);
        CarouselItemData[] nextCarousel = CollectCarouselItems(info?.Slideshow);
        SocialMediaItemData[] nextSocial = CollectSocialMediaItems(social, _region.SocialLinks);

        using (ThisInstanceLock.EnterScope())
        {
            if (_disposeEpoch != epoch)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            _newsItems = nextNews;
            _carouselItems = nextCarousel;
            _socialMediaItems = nextSocial;
            _isInitialized = true;
        }

        return 0;
    }

    private static void ExportEntries<TItem, TEntry>(
        TItem[] items,
        EntryPopulator<TItem, TEntry> populate,
        out nint handle,
        out int count,
        out bool isDisposable,
        out bool isAllocated)
        where TEntry : unmanaged, IDisposable
    {
        if (items.Length == 0)
        {
            handle = nint.Zero;
            count = 0;
            isDisposable = false;
            isAllocated = false;
            return;
        }

        PluginDisposableMemory<TEntry> memory =
            PluginDisposableMemory<TEntry>.Alloc(items.Length, isZeroed: true, isDisposable: true);
        try
        {
            populate(memory.AsSpan(0), items);
            PgrLauncherApiMedia.ExportMemory(memory, out handle, out count, out isDisposable, out isAllocated);
        }
        catch
        {
            PgrLauncherApiMedia.FreeDisposableMemory(ref memory);
            throw;
        }
    }

    private static NewsItemData[] CollectNewsItems(KuroGuidanceInfo? guidance)
    {
        if (guidance is null)
        {
            return [];
        }

        var collected = new List<NewsItemData>();
        AppendGuidanceSection(collected, guidance.Activity, LauncherNewsEntryType.Event);
        AppendGuidanceSection(collected, guidance.Notice, LauncherNewsEntryType.Notice);
        AppendGuidanceSection(collected, guidance.News, LauncherNewsEntryType.Info);

        return collected.Count == 0 ? [] : [.. collected];
    }

    private static void AppendGuidanceSection(
        List<NewsItemData> destination,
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
            destination.Add(new NewsItemData(title, description, url, postDate, entryType));
        }
    }

    private static CarouselItemData[] CollectCarouselItems(KuroSlideshowItem[]? slideshow)
    {
        if (slideshow is null || slideshow.Length == 0)
        {
            return [];
        }

        var collected = new List<CarouselItemData>(slideshow.Length);
        foreach (KuroSlideshowItem? item in slideshow)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Url))
            {
                continue;
            }

            string description = item.CarouselNotes?.Trim() ?? string.Empty;
            string imageUrl = item.Url.Trim();
            string clickUrl = item.JumpUrl?.Trim() ?? string.Empty;
            collected.Add(new CarouselItemData(description, imageUrl, clickUrl));
        }

        return collected.Count == 0 ? [] : [.. collected];
    }

    private static SocialMediaItemData[] CollectSocialMediaItems(
        KuroSocialMediaResponse? socialResponse,
        (string Name, string Url)[] fallbackSocialLinks)
    {
        if (socialResponse?.Data is { Length: > 0 } apiItems)
        {
            var apiCollected = new List<SocialMediaItemData>(apiItems.Length);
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
                apiCollected.Add(new SocialMediaItemData(item.Icon.Trim(), name, clickUrl, qrUrl, qrDesc));
            }

            if (apiCollected.Count > 0)
            {
                return [.. apiCollected];
            }
        }

        if (fallbackSocialLinks.Length == 0)
        {
            return [];
        }

        var collected = new List<SocialMediaItemData>(fallbackSocialLinks.Length);
        foreach ((string name, string url) in fallbackSocialLinks)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            collected.Add(new SocialMediaItemData(null, name.Trim(), url.Trim(), null, null));
        }

        return collected.Count == 0 ? [] : [.. collected];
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
        _newsItems = [];
        _carouselItems = [];
        _socialMediaItems = [];
    }

    private readonly record struct NewsItemData(
        string Title,
        string Description,
        string Url,
        string PostDate,
        LauncherNewsEntryType Type);

    private readonly record struct CarouselItemData(
        string Description,
        string ImageUrl,
        string ClickUrl);

    private readonly record struct SocialMediaItemData(
        string? IconUrl,
        string Name,
        string? ClickUrl,
        string? QrUrl,
        string? QrDesc);
}
