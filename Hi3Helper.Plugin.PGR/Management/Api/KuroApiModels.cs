using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Hi3Helper.Plugin.PGR.Management.Api;

internal sealed class KuroIndexResponse
{
    [JsonPropertyName("default")]
    public KuroChannelConfig? Default { get; set; }

    [JsonPropertyName("predownload")]
    public KuroChannelConfig? Predownload { get; set; }

    [JsonPropertyName("keyFileCheckList")]
    public string[]? KeyFileCheckList { get; set; }

    [JsonPropertyName("hashCacheCheckAccSwitch")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? HashCacheCheckAccSwitch { get; set; }
}

internal sealed class KuroChannelConfig
{
    [JsonPropertyName("cdnList")]
    public KuroCdnNode[]? CdnList { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("resources")]
    public string? Resources { get; set; }

    [JsonPropertyName("resourcesBasePath")]
    public string? ResourcesBasePath { get; set; }

    [JsonPropertyName("config")]
    public KuroGameConfigRef? Config { get; set; }
}

internal sealed class KuroCdnNode
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("P")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int P { get; set; }

    [JsonPropertyName("K1")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int K1 { get; set; }

    [JsonPropertyName("K2")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int K2 { get; set; }
}

internal sealed class KuroGameConfigRef
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("indexFile")]
    public string? IndexFile { get; set; }

    [JsonPropertyName("indexFileMd5")]
    public string? IndexFileMd5 { get; set; }

    [JsonPropertyName("baseUrl")]
    public string? BaseUrl { get; set; }

    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong Size { get; set; }

    [JsonPropertyName("unCompressSize")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong UnCompressSize { get; set; }

    [JsonPropertyName("patchType")]
    public string? PatchType { get; set; }

    [JsonPropertyName("patchConfig")]
    public KuroGameConfigRef[]? PatchConfig { get; set; }

    [JsonPropertyName("zipConfig")]
    public KuroGameConfigRef? ZipConfig { get; set; }

    [JsonPropertyName("ext")]
    public KuroGameConfigExt? Ext { get; set; }
}

internal sealed class KuroGameConfigExt
{
    [JsonPropertyName("maxFileSize")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong MaxFileSize { get; set; }
}

internal sealed class KuroResourceIndex
{
    [JsonPropertyName("resource")]
    public KuroResourceEntry[]? Resource { get; set; }
}

internal sealed class KuroPatchIndex
{
    [JsonPropertyName("resource")]
    public KuroResourceEntry[]? Resource { get; set; }

    [JsonPropertyName("deleteFiles")]
    public KuroPatchDeleteEntry[]? DeleteFiles { get; set; }

    [JsonPropertyName("groupInfos")]
    public KuroPatchGroupInfo[]? GroupInfos { get; set; }
}

internal sealed class KuroResourceEntry
{
    [JsonPropertyName("dest")]
    public string? Dest { get; set; }

    [JsonPropertyName("md5")]
    public string? Md5 { get; set; }

    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong Size { get; set; }

    [JsonPropertyName("fromFolder")]
    public string? FromFolder { get; set; }

    [JsonPropertyName("chunkInfos")]
    public KuroChunkInfo[]? ChunkInfos { get; set; }
}

internal sealed class KuroChunkInfo
{
    [JsonPropertyName("start")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong Start { get; set; }

    [JsonPropertyName("end")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong End { get; set; }

    [JsonPropertyName("md5")]
    public string? Md5 { get; set; }
}

internal sealed class KuroPatchDeleteEntry
{
    [JsonPropertyName("dest")]
    public string? Dest { get; set; }
}

internal sealed class KuroPatchGroupInfo
{
    [JsonPropertyName("dest")]
    public string? Dest { get; set; }

    [JsonPropertyName("srcFiles")]
    public KuroPatchFileRef[]? SrcFiles { get; set; }

    [JsonPropertyName("dstFiles")]
    public KuroPatchFileRef[]? DstFiles { get; set; }
}

internal sealed class KuroPatchFileRef
{
    [JsonPropertyName("dest")]
    public string? Dest { get; set; }

    [JsonPropertyName("md5")]
    public string? Md5 { get; set; }

    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ulong Size { get; set; }

    [JsonPropertyName("chunkInfos")]
    public KuroChunkInfo[]? ChunkInfos { get; set; }
}

internal sealed class KuroLauncherIndexResponse
{
    [JsonPropertyName("functionCode")]
    public KuroFunctionCode? FunctionCode { get; set; }
}

internal sealed class KuroFunctionCode
{
    [JsonPropertyName("background")]
    public string? Background { get; set; }

    [JsonPropertyName("backgroundSwitch")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? BackgroundSwitch { get; set; }
}

internal sealed class KuroBackgroundResponse
{
    [JsonPropertyName("functionSwitch")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int FunctionSwitch { get; set; }

    [JsonPropertyName("backgroundFile")]
    public string? BackgroundFile { get; set; }

    [JsonPropertyName("backgroundFileType")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int BackgroundFileType { get; set; }

    [JsonPropertyName("firstFrameImage")]
    public string? FirstFrameImage { get; set; }

    [JsonPropertyName("slogan")]
    public string? Slogan { get; set; }
}

internal sealed class KuroInformationResponse
{
    [JsonPropertyName("guidance")]
    public KuroGuidanceInfo? Guidance { get; set; }

    [JsonPropertyName("slideshow")]
    public KuroSlideshowItem[]? Slideshow { get; set; }
}

internal sealed class KuroGuidanceInfo
{
    [JsonPropertyName("activity")]
    public KuroGuidanceSection? Activity { get; set; }

    [JsonPropertyName("notice")]
    public KuroGuidanceSection? Notice { get; set; }

    [JsonPropertyName("news")]
    public KuroGuidanceSection? News { get; set; }
}

internal sealed class KuroGuidanceSection
{
    [JsonPropertyName("desc")]
    public string? Desc { get; set; }

    [JsonPropertyName("contents")]
    public KuroNewsItem[]? Contents { get; set; }
}

internal sealed class KuroNewsItem
{
    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("jumpUrl")]
    public string? JumpUrl { get; set; }

    [JsonPropertyName("time")]
    public string? Time { get; set; }
}

internal sealed class KuroSlideshowItem
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("jumpUrl")]
    public string? JumpUrl { get; set; }

    [JsonPropertyName("carouselNotes")]
    public string? CarouselNotes { get; set; }

    [JsonPropertyName("md5")]
    public string? Md5 { get; set; }
}

internal sealed class KuroSocialMediaResponse
{
    [JsonPropertyName("data")]
    public KuroSocialMediaItem[]? Data { get; set; }

    [JsonPropertyName("switch")]
    public int Switch { get; set; }
}

internal sealed class KuroSocialMediaItem
{
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("iconJumpUrl")]
    public string? IconJumpUrl { get; set; }

    [JsonPropertyName("qrCode")]
    public KuroSocialQrCode? QrCode { get; set; }
}

internal sealed class KuroSocialQrCode
{
    [JsonPropertyName("qrCodeUrl")]
    public string? QrCodeUrl { get; set; }

    [JsonPropertyName("qrCodeExplain")]
    public string? QrCodeExplain { get; set; }
}

internal sealed class KuroLauncherDownloadConfig
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("reUseVersion")]
    public string? ReUseVersion { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("isPreDownload")]
    public bool IsPreDownload { get; set; }

    [JsonPropertyName("appId")]
    public string? AppId { get; set; }
}

internal sealed class PgrPresetUserSettings
{
    [JsonPropertyName("customLaunchArguments")]
    public string? CustomLaunchArguments { get; set; }

    [JsonPropertyName("tokenOverride")]
    public string? TokenOverride { get; set; }

    [JsonPropertyName("appIdOverride")]
    public string? AppIdOverride { get; set; }

    [JsonPropertyName("discoveryUrlOverride")]
    public string? DiscoveryUrlOverride { get; set; }

    [JsonPropertyName("selfUpdateCdnOverride")]
    public string? SelfUpdateCdnOverride { get; set; }

    [JsonPropertyName("displayMode")]
    public string? DisplayMode { get; set; }

    [JsonPropertyName("resolutionWidth")]
    public int? ResolutionWidth { get; set; }

    [JsonPropertyName("resolutionHeight")]
    public int? ResolutionHeight { get; set; }

    [JsonPropertyName("vSyncEnabled")]
    public bool? VSyncEnabled { get; set; }

    [JsonPropertyName("fpsLimitIndex")]
    public int? FpsLimitIndex { get; set; }

    [JsonPropertyName("monitorIndex")]
    public int? MonitorIndex { get; set; }

    public PgrPresetUserSettings Clone() => new()
    {
        CustomLaunchArguments = CustomLaunchArguments,
        TokenOverride = TokenOverride,
        AppIdOverride = AppIdOverride,
        DiscoveryUrlOverride = DiscoveryUrlOverride,
        SelfUpdateCdnOverride = SelfUpdateCdnOverride,
        DisplayMode = DisplayMode,
        ResolutionWidth = ResolutionWidth,
        ResolutionHeight = ResolutionHeight,
        VSyncEnabled = VSyncEnabled,
        FpsLimitIndex = FpsLimitIndex,
        MonitorIndex = MonitorIndex
    };
}

internal sealed class PgrPluginSettingsDocument
{
    [JsonPropertyName("presets")]
    public Dictionary<string, PgrPresetUserSettings> Presets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PgrFileHashCacheEntry
{
    [JsonPropertyName("size")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long Size { get; set; }

    [JsonPropertyName("lastWriteTimeUtcTicks")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long LastWriteTimeUtcTicks { get; set; }

    [JsonPropertyName("md5")]
    public string Md5 { get; set; } = string.Empty;
}

internal sealed class PgrFileHashCacheDocument
{
    [JsonPropertyName("entries")]
    public Dictionary<string, PgrFileHashCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PgrPreloadStagingManifest
{
    [JsonPropertyName("targetVersion")]
    public string TargetVersion { get; set; } = string.Empty;

    [JsonPropertyName("sourceVersion")]
    public string SourceVersion { get; set; } = string.Empty;

    [JsonPropertyName("patchIndexUrl")]
    public string? PatchIndexUrl { get; set; }

    [JsonPropertyName("entries")]
    public List<string> Entries { get; set; } = [];
}
