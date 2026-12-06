using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;
using Microsoft.Extensions.Logging;

namespace Hi3Helper.Plugin.PGR.Management.Api;

internal sealed class KuroTokenInvalidException : Exception
{
    public string FailedUrl { get; }

    public int? StatusCode { get; }

    public string RegionProfileName { get; }

    public KuroTokenInvalidException(string regionProfileName, string failedUrl, int? statusCode, Exception? innerException = null)
        : base(BuildMessage(regionProfileName, failedUrl, statusCode), innerException)
    {
        RegionProfileName = regionProfileName;
        FailedUrl = failedUrl;
        StatusCode = statusCode;
    }

    private static string BuildMessage(string regionProfileName, string failedUrl, int? statusCode)
    {
        string statusText = statusCode.HasValue ? statusCode.Value.ToString() : "unknown";
        return $"Failed to fetch Kuro game index for region '{regionProfileName}' from '{failedUrl}' (HTTP {statusText}). " +
               "The launcher token or discovery endpoint may have rotated. Update 'api.token_override' or " +
               "'api.discovery_url_override' in Collapse Game Settings or 'pgr-plugin-settings.json'.";
    }
}

internal sealed class KuroApiClient
{
    private const string OssNoSuchKeyMarker = "<Code>NoSuchKey</Code>";

    private readonly Func<HttpClient> _httpClientProvider;
    private readonly PgrRegionDefinition _region;
    private readonly PgrPluginSettingsStore _settingsStore;

    // Caller must configure HttpClient with AutomaticDecompression = DecompressionMethods.None
    // so gzip magic-byte sniffing handles mislabeled octet-stream payloads reliably.
    public KuroApiClient(HttpClient httpClient, PgrRegionDefinition region, PgrPluginSettingsStore settingsStore)
        : this(
            CreateSingleClientProvider(httpClient),
            region,
            settingsStore)
    {
    }

    public KuroApiClient(Func<HttpClient> httpClientProvider, PgrRegionDefinition region, PgrPluginSettingsStore settingsStore)
    {
        _httpClientProvider = httpClientProvider ?? throw new ArgumentNullException(nameof(httpClientProvider));
        _region = region ?? throw new ArgumentNullException(nameof(region));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
    }

    private static Func<HttpClient> CreateSingleClientProvider(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        return () => httpClient;
    }

    public async Task<KuroIndexResponse> FetchGameIndexAsync(CancellationToken token)
    {
        (string[] hosts, string appId, string apiToken) = ResolveDiscoveryContext();
        if (hosts.Length == 0)
        {
            throw new KuroTokenInvalidException(_region.ProfileName, string.Empty, null);
        }

        (string Url, int? StatusCode, Exception? Cause)? tokenFailure = null;
        (string Url, int StatusCode)? httpFailure = null;
        Exception? networkFailure = null;

        foreach (string rawHost in hosts)
        {
            token.ThrowIfCancellationRequested();

            string host = rawHost.Trim().TrimEnd('/');
            string url = $"{host}/launcher/game/{_region.GameId}/{appId}_{apiToken}/index.json";

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                tokenFailure ??= (url, null, null);
                continue;
            }

            try
            {
                using HttpResponseMessage response = await SendJsonGetAsync(uri, token).ConfigureAwait(false);

                byte[] rawBytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                int statusCode = (int)response.StatusCode;

                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    tokenFailure = (url, statusCode, null);
                    continue;
                }

                byte[] payload;
                try
                {
                    payload = DecompressIfGzip(rawBytes);
                }
                catch (InvalidDataException ex)
                {
                    tokenFailure = (url, statusCode, ex);
                    continue;
                }

                if (ContainsOssNoSuchKey(payload))
                {
                    tokenFailure = (url, statusCode, null);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    httpFailure = (url, statusCode);
                    continue;
                }

                KuroIndexResponse? parsed = JsonSerializer.Deserialize(payload, PgrJsonContext.Default.KuroIndexResponse);
                if (parsed is null)
                {
                    tokenFailure = (url, statusCode, null);
                    continue;
                }

                return parsed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (JsonException ex)
            {
                tokenFailure = (url, 200, ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                networkFailure = ex;
            }
        }

        if (tokenFailure is not null)
        {
            throw new KuroTokenInvalidException(
                _region.ProfileName,
                tokenFailure.Value.Url,
                tokenFailure.Value.StatusCode,
                tokenFailure.Value.Cause);
        }

        if (httpFailure is not null)
        {
            throw new HttpRequestException(
                $"Failed to fetch Kuro game index from all discovery hosts. Last HTTP status: {httpFailure.Value.StatusCode} ({httpFailure.Value.Url}).",
                null,
                (HttpStatusCode)httpFailure.Value.StatusCode);
        }

        if (networkFailure is not null)
        {
            ExceptionDispatchInfo.Capture(networkFailure).Throw();
        }

        throw new KuroTokenInvalidException(_region.ProfileName, string.Empty, null);
    }

    public Task<KuroLauncherIndexResponse?> FetchLauncherIndexAsync(CancellationToken token)
    {
        return FetchOptionalDiscoveryJsonAsync(
            (appId, apiToken) => $"/launcher/launcher/{appId}_{apiToken}/{_region.GameId}/index.json",
            PgrJsonContext.Default.KuroLauncherIndexResponse,
            token);
    }

    public Task<KuroBackgroundResponse?> FetchBackgroundAsync(string backgroundCode, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(backgroundCode))
        {
            return Task.FromResult<KuroBackgroundResponse?>(null);
        }

        string escapedCode = Uri.EscapeDataString(backgroundCode.Trim());
        string escapedLang = Uri.EscapeDataString(_region.Language);

        return FetchOptionalDiscoveryJsonAsync(
            (appId, apiToken) => $"/launcher/{appId}_{apiToken}/{_region.GameId}/background/{escapedCode}/{escapedLang}.json",
            PgrJsonContext.Default.KuroBackgroundResponse,
            token);
    }

    public Task<KuroInformationResponse?> FetchInformationAsync(CancellationToken token)
    {
        string escapedLang = Uri.EscapeDataString(_region.Language);

        return FetchOptionalDiscoveryJsonAsync(
            (appId, apiToken) => $"/launcher/{appId}_{apiToken}/{_region.GameId}/information/{escapedLang}.json",
            PgrJsonContext.Default.KuroInformationResponse,
            token);
    }

    public Task<KuroSocialMediaResponse?> FetchSocialMediaAsync(CancellationToken token)
    {
        string escapedLang = Uri.EscapeDataString(_region.Language);

        return FetchOptionalDiscoveryJsonAsync(
            (appId, apiToken) => $"/launcher/{_region.GameId}/{appId}_{apiToken}/social/{escapedLang}.json",
            PgrJsonContext.Default.KuroSocialMediaResponse,
            token);
    }

    public async Task<T> FetchFromCdnJsonAsync<T>(
        IReadOnlyList<string> cdnRoots,
        string relativePath,
        JsonTypeInfo<T> typeInfo,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(cdnRoots);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(typeInfo);

        if (cdnRoots.Count == 0)
        {
            throw new ArgumentException("At least one CDN root must be provided.", nameof(cdnRoots));
        }

        Exception? lastException = null;

        foreach (string cdnRoot in cdnRoots)
        {
            token.ThrowIfCancellationRequested();

            Uri targetUri = BuildCdnUri(cdnRoot, relativePath);
            try
            {
                using HttpResponseMessage response = await SendJsonGetAsync(targetUri, token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    lastException = new HttpRequestException(
                        $"CDN request failed with HTTP {(int)response.StatusCode} for '{targetUri}'.",
                        null,
                        response.StatusCode);
                    continue;
                }

                byte[] rawBytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                byte[] payload = DecompressIfGzip(rawBytes);

                T? parsed = JsonSerializer.Deserialize(payload, typeInfo);
                if (parsed is null)
                {
                    lastException = new InvalidDataException($"CDN JSON payload deserialized to null for '{targetUri}'.");
                    continue;
                }

                return parsed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
            {
                lastException = ex;
            }
        }

        if (lastException is not null)
        {
            ExceptionDispatchInfo.Capture(lastException).Throw();
        }

        throw new HttpRequestException($"Failed to fetch '{relativePath}' from all CDN roots.");
    }

    public static string[] OrderCdnRoots(KuroCdnNode[]? cdnList)
    {
        if (cdnList is null || cdnList.Length == 0)
        {
            return [];
        }

        var candidates = new List<(string NormalizedUrl, int Weight, int Index)>(cdnList.Length);

        for (int i = 0; i < cdnList.Length; i++)
        {
            KuroCdnNode? node = cdnList[i];
            if (node is null || string.IsNullOrWhiteSpace(node.Url))
            {
                continue;
            }

            string trimmed = node.Url.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            string normalized = trimmed.EndsWith('/') ? trimmed : trimmed + "/";
            candidates.Add((normalized, node.P, i));
        }

        candidates.Sort(static (left, right) =>
        {
            int leftGroup = left.Weight > 0 ? 0 : 1;
            int rightGroup = right.Weight > 0 ? 0 : 1;
            int groupCmp = leftGroup.CompareTo(rightGroup);
            if (groupCmp != 0)
            {
                return groupCmp;
            }

            int weightCmp = right.Weight.CompareTo(left.Weight);
            return weightCmp != 0 ? weightCmp : left.Index.CompareTo(right.Index);
        });

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(candidates.Count);

        foreach ((string normalizedUrl, _, _) in candidates)
        {
            if (seen.Add(normalizedUrl))
            {
                result.Add(normalizedUrl);
            }
        }

        return [.. result];
    }

    public static byte[] DecompressIfGzip(byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);

        if (rawBytes.Length < 2 || rawBytes[0] != 0x1F || rawBytes[1] != 0x8B)
        {
            return rawBytes;
        }

        using var input = new MemoryStream(rawBytes, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    public static Uri BuildCdnUri(string cdnRoot, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cdnRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        string normalizedRoot = cdnRoot.Trim();
        if (!normalizedRoot.EndsWith('/'))
        {
            normalizedRoot += "/";
        }

        if (!Uri.TryCreate(normalizedRoot, UriKind.Absolute, out Uri? rootUri) ||
            (rootUri.Scheme != Uri.UriSchemeHttp && rootUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Invalid CDN root URI: '{cdnRoot}'.", nameof(cdnRoot));
        }

        string trimmedRelative = relativePath.Trim();
        if (trimmedRelative.IndexOf('\0') >= 0)
        {
            throw new InvalidDataException($"CDN relative path contains a NUL byte: '{relativePath}'.");
        }

        string normalizedSlashes = trimmedRelative.Replace('\\', '/');
        if (normalizedSlashes.StartsWith("//", StringComparison.Ordinal) ||
            normalizedSlashes.Contains("://", StringComparison.Ordinal) ||
            Uri.TryCreate(normalizedSlashes, UriKind.Absolute, out _))
        {
            throw new InvalidDataException($"CDN relative path must not contain a scheme or host override: '{relativePath}'.");
        }

        string normalizedRelative = normalizedSlashes.TrimStart('/');
        if (normalizedRelative.Length == 0)
        {
            throw new ArgumentException("Relative path cannot be empty.", nameof(relativePath));
        }

        if (!Uri.TryCreate(normalizedRelative, UriKind.Relative, out _))
        {
            throw new InvalidDataException($"Invalid CDN relative URI: '{relativePath}'.");
        }

        string pathPart = normalizedRelative.Split(['?', '#'], 2)[0];
        foreach (string segment in pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or ".." ||
                Uri.UnescapeDataString(segment) is "." or "..")
            {
                throw new InvalidDataException($"CDN relative path contains directory traversal segment: '{relativePath}'.");
            }
        }

        var resultUri = new Uri(rootUri, normalizedRelative);
        if (!resultUri.IsAbsoluteUri ||
            !string.Equals(resultUri.Scheme, rootUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(resultUri.Host, rootUri.Host, StringComparison.OrdinalIgnoreCase) ||
            resultUri.Port != rootUri.Port ||
            !resultUri.AbsolutePath.StartsWith(rootUri.AbsolutePath, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"CDN relative path '{relativePath}' escaped root '{cdnRoot}'.");
        }

        return resultUri;
    }

    internal static bool TryCreateReEncodedUri(Uri originalUri, out Uri reEncodedUri)
    {
        ArgumentNullException.ThrowIfNull(originalUri);

        string authority = originalUri.GetLeftPart(UriPartial.Authority);
        string decodedPath = Uri.UnescapeDataString(originalUri.AbsolutePath);
        string[] segments = decodedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.EscapeDataString(segments[i]);
        }

        string encodedPath = string.Join("/", segments);
        string rebuilt = encodedPath.Length > 0
            ? $"{authority}/{encodedPath}{originalUri.Query}"
            : $"{authority}/{originalUri.Query}";

        if (!string.Equals(rebuilt, originalUri.AbsoluteUri, StringComparison.Ordinal) &&
            Uri.TryCreate(rebuilt, UriKind.Absolute, out Uri? candidate) &&
            string.Equals(candidate.Scheme, originalUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Host, originalUri.Host, StringComparison.OrdinalIgnoreCase) &&
            candidate.Port == originalUri.Port)
        {
            reEncodedUri = candidate;
            return true;
        }

        reEncodedUri = originalUri;
        return false;
    }

    private async Task<T?> FetchOptionalDiscoveryJsonAsync<T>(
        Func<string, string, string> relativePathFactory,
        JsonTypeInfo<T> typeInfo,
        CancellationToken token) where T : class
    {
        (string[] hosts, string appId, string apiToken) = ResolveDiscoveryContext();
        string relativePath = relativePathFactory(appId, apiToken);

        foreach (string rawHost in hosts)
        {
            token.ThrowIfCancellationRequested();

            string url = rawHost.Trim().TrimEnd('/') + relativePath;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            try
            {
                using HttpResponseMessage response = await SendJsonGetAsync(uri, token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                byte[] rawBytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                byte[] payload = DecompressIfGzip(rawBytes);

                if (ContainsOssNoSuchKey(payload))
                {
                    continue;
                }

                T? parsed = JsonSerializer.Deserialize(payload, typeInfo);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
            {
                TryLogWarning(ex, "Optional discovery endpoint request failed for '{0}'.", url);
            }
        }

        return null;
    }

    private (string[] Hosts, string AppId, string Token) ResolveDiscoveryContext()
    {
        PgrPresetUserSettings settings = _settingsStore.GetPresetSettings(_region.ProfileName);

        string appId = !string.IsNullOrWhiteSpace(settings.AppIdOverride)
            ? settings.AppIdOverride.Trim()
            : _region.DefaultAppId;

        string apiToken = !string.IsNullOrWhiteSpace(settings.TokenOverride)
            ? settings.TokenOverride.Trim()
            : _region.DefaultToken;

        string[] hosts = !string.IsNullOrWhiteSpace(settings.DiscoveryUrlOverride)
            ? [settings.DiscoveryUrlOverride.Trim().TrimEnd('/')]
            : _region.DiscoveryHosts;

        return (hosts, appId, apiToken);
    }

    private async Task<HttpResponseMessage> SendJsonGetAsync(Uri uri, CancellationToken token)
    {
        HttpClient httpClient = _httpClientProvider();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        return await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
    }

    private static bool ContainsOssNoSuchKey(byte[] payload)
    {
        if (payload.Length == 0)
        {
            return false;
        }

        int inspectLen = Math.Min(payload.Length, 2048);
        string text = Encoding.UTF8.GetString(payload, 0, inspectLen);
        return text.Contains(OssNoSuchKeyMarker, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryLogWarning(Exception exception, string message, params object?[] args)
    {
        try
        {
            SharedStatic.InstanceLogger?.LogWarning(exception, message, args);
        }
        catch
        {
        }
    }
}
