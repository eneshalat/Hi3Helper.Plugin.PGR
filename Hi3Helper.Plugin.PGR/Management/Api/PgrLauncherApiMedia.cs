using System;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;

namespace Hi3Helper.Plugin.PGR.Management.Api;

[GeneratedComClass]
internal partial class PgrLauncherApiMedia : LauncherApiMediaBase, IDisposable
{
    private readonly KuroApiClient _apiClient;
    private readonly bool _ownsHttpClient;

    private HttpClient? _httpClient;
    private bool _isInitialized;
    private bool _disposed;
    private LauncherBackgroundFlag _backgroundFlag = LauncherBackgroundFlag.None;
    private LauncherBackgroundFlag _logoFlag = LauncherBackgroundFlag.None;
    private PluginDisposableMemory<LauncherPathEntry> _backgroundEntries = PluginDisposableMemory<LauncherPathEntry>.Empty;
    private PluginDisposableMemory<LauncherPathEntry> _logoEntries = PluginDisposableMemory<LauncherPathEntry>.Empty;

    public PgrLauncherApiMedia(
        PgrRegionDefinition region,
        PgrPluginSettingsStore settingsStore,
        HttpClient? httpClientOverride = null)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(settingsStore);

        if (httpClientOverride is not null)
        {
            _httpClient = httpClientOverride;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = PgrGameManager.CreateDefaultHttpClient();
            _ownsHttpClient = true;
        }

        _apiClient = new KuroApiClient(_httpClient, region, settingsStore);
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

    internal HttpClient? CurrentHttpClient => _httpClient;

    protected override HttpClient ApiResponseHttpClient
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed || _httpClient is null, this);
            return _httpClient;
        }
        set => _httpClient = value;
    }

    internal Task<int> InitializeAsync(CancellationToken token) => InitAsync(token);

    internal Task DownloadAssetInternalAsync(string fileUrl, System.IO.Stream outputStream, CancellationToken token) =>
        DownloadAssetAsyncInner(ApiResponseHttpClient, fileUrl, outputStream, PluginDisposableMemory<byte>.Empty, static (_, _, _) => { }, token);

    internal void InvalidateCache()
    {
        using (ThisInstanceLock.EnterScope())
        {
            ResetStateUnlocked();
        }
    }

    public override void GetBackgroundFlag(out LauncherBackgroundFlag result)
    {
        using (ThisInstanceLock.EnterScope())
        {
            result = _backgroundFlag;
        }
    }

    public override void GetLogoFlag(out LauncherBackgroundFlag result)
    {
        using (ThisInstanceLock.EnterScope())
        {
            result = _logoFlag;
        }
    }

    public override void GetBackgroundEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        using (ThisInstanceLock.EnterScope())
        {
            ExportMemory(_backgroundEntries, out handle, out count, out isDisposable, out isAllocated);
        }
    }

    public override void GetLogoOverlayEntries(out nint handle, out int count, out bool isDisposable, out bool isAllocated)
    {
        using (ThisInstanceLock.EnterScope())
        {
            ExportMemory(_logoEntries, out handle, out count, out isDisposable, out isAllocated);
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
            ResetStateUnlocked();

            if (_ownsHttpClient)
            {
                _httpClient?.Dispose();
            }

            _httpClient = null;
        }

        GC.SuppressFinalize(this);
    }

    protected override async Task<int> InitAsync(CancellationToken token)
    {
        using (ThisInstanceLock.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isInitialized)
            {
                return 0;
            }
        }

        KuroLauncherIndexResponse? launcherIndex = await _apiClient.FetchLauncherIndexAsync(token).ConfigureAwait(false);
        using (ThisInstanceLock.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        string? backgroundCode = launcherIndex?.FunctionCode?.Background;

        KuroBackgroundResponse? background = !string.IsNullOrWhiteSpace(backgroundCode)
            ? await _apiClient.FetchBackgroundAsync(backgroundCode, token).ConfigureAwait(false)
            : null;

        LauncherBackgroundFlag nextBgFlag = LauncherBackgroundFlag.None;
        string? nextBgUrl = null;
        LauncherBackgroundFlag nextLogoFlag = LauncherBackgroundFlag.None;
        string? nextLogoUrl = null;

        if (background is not null)
        {
            if (background.BackgroundFileType == 2 && !string.IsNullOrWhiteSpace(background.BackgroundFile))
            {
                nextBgFlag = LauncherBackgroundFlag.TypeIsVideo | LauncherBackgroundFlag.IsSourceFile;
                nextBgUrl = background.BackgroundFile.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(background.BackgroundFile))
            {
                nextBgFlag = LauncherBackgroundFlag.TypeIsImage | LauncherBackgroundFlag.IsSourceFile;
                nextBgUrl = background.BackgroundFile.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(background.FirstFrameImage))
            {
                nextBgFlag = LauncherBackgroundFlag.TypeIsImage | LauncherBackgroundFlag.IsSourceFile;
                nextBgUrl = background.FirstFrameImage.Trim();
            }

            if (!string.IsNullOrWhiteSpace(background.Slogan))
            {
                nextLogoFlag = LauncherBackgroundFlag.TypeIsImage | LauncherBackgroundFlag.IsSourceFile;
                nextLogoUrl = background.Slogan.Trim();
            }
        }

        using (ThisInstanceLock.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            PluginDisposableMemory<LauncherPathEntry> nextBgEntries = AllocateSinglePathEntry(nextBgUrl);
            PluginDisposableMemory<LauncherPathEntry> nextLogoEntries;
            try
            {
                nextLogoEntries = AllocateSinglePathEntry(nextLogoUrl);
            }
            catch
            {
                FreeDisposableMemory(ref nextBgEntries);
                throw;
            }

            FreeDisposableMemory(ref _backgroundEntries);
            FreeDisposableMemory(ref _logoEntries);

            _backgroundFlag = nextBgFlag;
            _logoFlag = nextLogoFlag;
            _backgroundEntries = nextBgEntries;
            _logoEntries = nextLogoEntries;
            _isInitialized = true;
        }

        return 0;
    }

    private static PluginDisposableMemory<LauncherPathEntry> AllocateSinglePathEntry(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return PluginDisposableMemory<LauncherPathEntry>.Empty;
        }

        PluginDisposableMemory<LauncherPathEntry> memory =
            PluginDisposableMemory<LauncherPathEntry>.Alloc(1, isZeroed: true, isDisposable: false);
        try
        {
            memory[0].Write(url.AsSpan(), Span<byte>.Empty);
            return memory;
        }
        catch
        {
            FreeDisposableMemory(ref memory);
            throw;
        }
    }

    private void ResetStateUnlocked()
    {
        _isInitialized = false;
        _backgroundFlag = LauncherBackgroundFlag.None;
        _logoFlag = LauncherBackgroundFlag.None;
        FreeDisposableMemory(ref _backgroundEntries);
        FreeDisposableMemory(ref _logoEntries);
    }

    internal static void ExportMemory<T>(
        PluginDisposableMemory<T> memory,
        out nint handle,
        out int count,
        out bool isDisposable,
        out bool isAllocated)
        where T : unmanaged
    {
        if (memory.IsEmpty || memory.Length <= 0)
        {
            handle = nint.Zero;
            count = 0;
            isDisposable = false;
            isAllocated = false;
            return;
        }

        handle = memory.AsSafePointer();
        count = memory.Length;
        isDisposable = memory.IsDisposable != 0;
        isAllocated = true;
    }

    internal static void FreeDisposableMemory<T>(ref PluginDisposableMemory<T> memory)
        where T : unmanaged, IDisposable
    {
        if (memory.IsEmpty)
        {
            memory = PluginDisposableMemory<T>.Empty;
            return;
        }

        Span<T> span = memory.AsSpan(0);
        for (int i = 0; i < span.Length; i++)
        {
            span[i].Dispose();
        }

        memory.ForceDispose();
        memory = PluginDisposableMemory<T>.Empty;
    }
}
