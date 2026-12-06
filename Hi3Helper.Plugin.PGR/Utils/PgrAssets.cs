using System;

namespace Hi3Helper.Plugin.PGR.Utils;

internal static class PgrAssets
{
    internal const string OfficialAppIconUrl =
        "https://is1-ssl.mzstatic.com/image/thumb/Purple211/v4/f2/db/86/f2db8629-a697-d3a8-345c-16e1cc9c6f89/AppIcon-1x_U007emarketing-0-8-0-85-220-0.png/512x512bb.jpg";

    internal const string OfficialPosterUrl =
        "https://zspms-alicdn-gamestarter.kurogame.net/launcher/clientUpload/pwzxiysqkrm93ow6h4.webp";

    public static string GetPluginAppIconBase64() => Convert.ToBase64String(PgrImageData.PgrAppIconData);

    public static string GetNotificationPosterBase64() => Convert.ToBase64String(PgrImageData.PgrPosterData);
}
