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
        ZoneDescription: "Punishing: Gray Raven is a fast-paced 3D post-apocalyptic sci-fi action RPG. As the Commandant of the Gray Raven squad, lead your Constructs in high-speed tactical combat to reclaim Earth from the Punishing Virus.",
        ZoneHomePageUrl: "https://pgr.kurogame.net/",
        LauncherGameDirectoryName: "Punishing Gray Raven",
        SupportedLanguages: ["English", "Japanese", "Chinese", "Korean"],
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
        ZoneDescription: "Punishing: Gray Raven Mainland China official server (G148). Lead the Gray Raven Construct squad in high-speed 3D sci-fi action combat to reclaim Earth from the Punishing Virus.",
        ZoneHomePageUrl: "https://pns.kurogames.com/",
        LauncherGameDirectoryName: "Punishing Gray Raven",
        SupportedLanguages: ["Chinese"],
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
