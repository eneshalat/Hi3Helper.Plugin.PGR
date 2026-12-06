using System;
using Hi3Helper.Plugin.Core;
using Microsoft.Extensions.Logging;

namespace Hi3Helper.Plugin.PGR.Utils;

internal static class PgrLog
{
    public static void Warn(string message, params object?[] args)
    {
        ILogger? logger = SharedStatic.InstanceLogger;
        if (logger is null)
        {
            return;
        }

        try
        {
            logger.LogWarning(message, args);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NullReferenceException)
        {
        }
    }

    public static void Warn(Exception exception, string message, params object?[] args)
    {
        ILogger? logger = SharedStatic.InstanceLogger;
        if (logger is null)
        {
            return;
        }

        try
        {
            logger.LogWarning(exception, message, args);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NullReferenceException)
        {
        }
    }
}
