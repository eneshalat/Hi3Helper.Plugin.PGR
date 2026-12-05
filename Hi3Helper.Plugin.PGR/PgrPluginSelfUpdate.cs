using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core.Update;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Management.Settings;

namespace Hi3Helper.Plugin.PGR;

[GeneratedComClass]
internal partial class PgrPluginSelfUpdate : PluginSelfUpdateBase, IDisposable
{
    private static readonly string[] DefaultCdnMirrors =
    [
        "https://r2.bagelnl.my.id/cl-cdn/inhouse-plugin/pgr/",
        "https://cdn.collapselauncher.com/cl-cdn/inhouse-plugin/pgr/",
        "https://github.com/CollapseLauncher/CollapseLauncher-ReleaseRepo/raw/main/inhouse-plugin/pgr/",
        "https://gitlab.com/bagusnl/CollapseLauncher-ReleaseRepo/-/raw/main/inhouse-plugin/pgr/",
        "https://cnb.cool/CollapseLauncher/ReleaseRepo/-/git/raw/main/inhouse-plugin/pgr/"
    ];

    private readonly PgrPluginSettingsStore _settingsStore;
    private readonly HttpClient _updateHttpClient;

    public PgrPluginSelfUpdate(PgrPluginSettingsStore? settingsStore = null, HttpClient? httpClientOverride = null)
    {
        _settingsStore = settingsStore ?? new PgrPluginSettingsStore();
        _updateHttpClient = httpClientOverride ?? CreateDefaultUpdateHttpClient();
    }

    protected override ReadOnlySpan<string> BaseCdnUrlSpan => BuildCdnUrls();

    protected override HttpClient UpdateHttpClient => _updateHttpClient;

    private string[] BuildCdnUrls()
    {
        List<string>? overrides = null;
        HashSet<string>? seen = null;

        foreach (PgrRegionDefinition region in PgrRegionDefinition.AllRegions)
        {
            PgrPresetUserSettings settings = _settingsStore.GetPresetSettings(region.ProfileName);
            string? rawOverride = settings.SelfUpdateCdnOverride;
            if (string.IsNullOrWhiteSpace(rawOverride))
            {
                continue;
            }

            string normalized = rawOverride.Trim().TrimEnd('/') + "/";
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            overrides ??= new List<string>(2);
            seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (seen.Add(normalized))
            {
                overrides.Add(normalized);
            }
        }

        if (overrides is null || overrides.Count == 0)
        {
            return DefaultCdnMirrors;
        }

        var combined = new List<string>(overrides.Count + DefaultCdnMirrors.Length);
        combined.AddRange(overrides);

        foreach (string mirror in DefaultCdnMirrors)
        {
            if (seen!.Add(mirror))
            {
                combined.Add(mirror);
            }
        }

        return combined.ToArray();
    }

    private static HttpClient CreateDefaultUpdateHttpClient() =>
        new PluginHttpClientBuilder()
            .AllowRedirections()
            .AllowUntrustedCert()
            .Create();
}
