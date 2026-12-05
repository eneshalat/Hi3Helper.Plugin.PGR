using System.Collections.Generic;

namespace Hi3Helper.Plugin.PGR.Management.PresetConfig;

internal sealed record PgrRegionDefinition(
    string ProfileName,
    string GameId,
    string DefaultAppId,
    string DefaultToken,
    string[] DiscoveryHosts,
    string Language,
    string ZoneName,
    string ZoneFullName,
    string ZoneDescription,
    string ZoneHomePageUrl,
    string LauncherGameDirectoryName,
    string[] SupportedLanguages,
    (string Name, string Url)[] SocialLinks)
{
    public static PgrRegionDefinition Global { get; } = new(
        ProfileName: "PgrGlobal",
        GameId: "G143",
        DefaultAppId: "50015",
        DefaultToken: "LWdk9D2Ep9mpJmqBZZkcPBU2YNraEWBQ",
        DiscoveryHosts:
        [
            "https://prod-alicdn-gamestarter.kurogame.com",
            "https://prod-volcdn-gamestarter.kurogame.net"
        ],
        Language: "en",
        ZoneName: "Global",
        ZoneFullName: "Punishing: Gray Raven (Global)",
        ZoneDescription: "Punishing: Gray Raven Global official server (G143).",
        ZoneHomePageUrl: "https://pgr.kurogame.net/",
        LauncherGameDirectoryName: "Punishing Gray Raven",
        SupportedLanguages: ["en"],
        SocialLinks:
        [
            ("Official Website", "https://pgr.kurogame.net/"),
            ("X / Twitter", "https://x.com/PGR_GLOBAL"),
            ("YouTube", "https://www.youtube.com/@PunishingGrayRaven"),
            ("Discord", "https://discord.com/invite/pgr")
        ]);

    public static PgrRegionDefinition CnOfficial { get; } = new(
        ProfileName: "PgrCn",
        GameId: "G148",
        DefaultAppId: "10012",
        DefaultToken: "RnIUKs3r59Csliu3N0rl5uRWWBOFDaJL",
        DiscoveryHosts:
        [
            "https://prod-cn-alicdn-gamestarter.kurogame.com",
            "https://prod-volcdn-gamestarter.kurogame.xyz"
        ],
        Language: "zh-Hans",
        ZoneName: "CN Official",
        ZoneFullName: "战双帕弥什 (官服)",
        ZoneDescription: "Punishing: Gray Raven Mainland China official server (G148).",
        ZoneHomePageUrl: "https://pns.kurogames.com/",
        LauncherGameDirectoryName: "Punishing Gray Raven",
        SupportedLanguages: ["zh-Hans"],
        SocialLinks:
        [
            ("官方网站", "https://pns.kurogames.com/"),
            ("Bilibili", "https://space.bilibili.com/427975920"),
            ("微博", "https://weibo.com/u/7038060354")
        ]);

    public static IReadOnlyList<PgrRegionDefinition> AllRegions { get; } =
    [
        Global,
        CnOfficial
    ];
}
