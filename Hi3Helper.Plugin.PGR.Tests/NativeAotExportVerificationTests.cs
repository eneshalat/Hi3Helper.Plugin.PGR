using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Hi3Helper.Plugin.Core.Management;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class NativeAotExportVerificationTests
{
    private static readonly string[] RequiredExports =
    [
        "GetPluginStandardVersion",
        "GetPluginVersion",
        "GetPlugin",
        "FreePlugin",
        "SetLoggerCallback",
        "SetDnsResolverCallback",
        "SetDnsResolverCallbackAsync",
        "GetPluginUpdateCdnList",
        "LaunchGameFromGameManagerAsync",
        "IsGameRunning",
        "WaitRunningGameAsync",
        "KillRunningGame",
        "GetCurrentDiscordPresenceInfo",
        "StartResizableWindowHookAsync",
        "RegisterSpeedThrottlerService",
        "SetPerFileProgressCallback",
        "GetGameSettingsPage",
        "SetGameSettingValue",
        "ApplyGameSettings",
        "GetCurrentPluginPath",
        "GetCurrentPluginDirectory",
        "GetCurrentLoaderPath",
        "GetCurrentLoaderDirectory"
    ];

    [Fact]
    public unsafe void NativeAot_PublishedDll_ExportsAllRequiredEntryPointsAndMetadata()
    {
        string? repoRoot = FindRepoRoot();
        bool requireAotDll = string.Equals(
            Environment.GetEnvironmentVariable("PGR_REQUIRE_AOT_DLL"),
            "1",
            StringComparison.Ordinal);

        if (repoRoot is null)
        {
            if (requireAotDll)
            {
                Assert.Fail("Could not locate repository root (Hi3Helper.Plugin.PGR.sln) while PGR_REQUIRE_AOT_DLL=1.");
            }

            return;
        }

        string dllPath = Path.Combine(repoRoot, "publish", "Release", "PGR.dll");
        if (!File.Exists(dllPath))
        {
            if (requireAotDll)
            {
                Assert.Fail($"NativeAOT binary was not found at '{dllPath}' while PGR_REQUIRE_AOT_DLL=1.");
            }

            return;
        }

        // NativeAOT runtime modules register process-lifetime state on load; keep loaded until test host exit.
        nint moduleHandle = NativeLibrary.Load(dllPath);
        Assert.NotEqual(nint.Zero, moduleHandle);

        nint tryGetApiExportAddr = NativeLibrary.GetExport(moduleHandle, "TryGetApiExport");
        Assert.NotEqual(nint.Zero, tryGetApiExportAddr);

        var tryGetApiExport = (delegate* unmanaged[Cdecl]<char*, void**, int>)tryGetApiExportAddr;
        var resolved = new Dictionary<string, nint>(RequiredExports.Length, StringComparer.Ordinal);

        foreach (string exportName in RequiredExports)
        {
            fixed (char* namePtr = exportName)
            {
                void* delegatePtr = null;
                int hr = tryGetApiExport(namePtr, &delegatePtr);
                Assert.True(hr == 0, $"TryGetApiExport('{exportName}') returned {hr}, expected 0.");
                Assert.True(delegatePtr != null, $"TryGetApiExport('{exportName}') returned null pointer.");
                resolved[exportName] = (nint)delegatePtr;
            }
        }

        fixed (char* missingPtr = "NonExistentExport_PGR")
        {
            void* missingDelegate = null;
            int missingHr = tryGetApiExport(missingPtr, &missingDelegate);
            Assert.NotEqual(0, missingHr);
            Assert.True(missingDelegate == null);
        }

        var getStandardVersion = (delegate* unmanaged[Cdecl]<GameVersion*>)resolved["GetPluginStandardVersion"];
        GameVersion* standardVersionPtr = getStandardVersion();
        Assert.True(standardVersionPtr != null);
        Assert.Equal(new GameVersion(0, 1, 7, 0), *standardVersionPtr);

        var getPluginVersion = (delegate* unmanaged[Cdecl]<GameVersion*>)resolved["GetPluginVersion"];
        GameVersion* pluginVersionPtr = getPluginVersion();
        Assert.True(pluginVersionPtr != null);
        Assert.Equal(new GameVersion(0, 1, 0, 0), *pluginVersionPtr);

        var getPlugin = (delegate* unmanaged[Cdecl]<nint>)resolved["GetPlugin"];
        nint pluginUnknown = getPlugin();
        Assert.NotEqual(nint.Zero, pluginUnknown);

        Marshal.Release(pluginUnknown);

        var freePlugin = (delegate* unmanaged[Cdecl]<void>)resolved["FreePlugin"];
        freePlugin();
    }

    private static string? FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Hi3Helper.Plugin.PGR.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }
}
