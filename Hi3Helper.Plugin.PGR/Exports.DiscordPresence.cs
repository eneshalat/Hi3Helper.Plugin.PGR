using Hi3Helper.Plugin.Core.DiscordPresence;

namespace Hi3Helper.Plugin.PGR;

public partial class Exports
{
    protected override bool GetCurrentDiscordPresenceInfoCore(
        DiscordPresenceExtension.DiscordPresenceContext context,
        out ulong presenceId,
        out string? largeIconUrl,
        out string? largeIconTooltip,
        out string? smallIconUrl,
        out string? smallIconTooltip)
    {
        presenceId = 0;
        largeIconUrl = null;
        largeIconTooltip = null;
        smallIconUrl = null;
        smallIconTooltip = null;
        return false;
    }
}
