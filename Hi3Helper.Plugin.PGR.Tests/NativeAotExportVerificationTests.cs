using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.PresetConfig;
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
        Assert.Equal(new GameVersion(0, 2, 0, 0), *pluginVersionPtr);

        var getPlugin = (delegate* unmanaged[Cdecl]<nint>)resolved["GetPlugin"];
        nint pluginUnknown = getPlugin();
        Assert.NotEqual(nint.Zero, pluginUnknown);

        Marshal.Release(pluginUnknown);

        var freePlugin = (delegate* unmanaged[Cdecl]<void>)resolved["FreePlugin"];
        freePlugin();
    }

    [Fact]
    public unsafe void NativeAot_PublishedDll_SourceGenJsonRoundTripThroughComGameManager()
    {
        string? repoRoot = FindRepoRoot();
        bool requireAotDll = string.Equals(
            Environment.GetEnvironmentVariable("PGR_REQUIRE_AOT_DLL"),
            "1",
            StringComparison.Ordinal);

        string? dllPath = repoRoot is null ? null : Path.Combine(repoRoot, "publish", "Release", "PGR.dll");
        if (dllPath is null || !File.Exists(dllPath))
        {
            if (requireAotDll)
            {
                Assert.Fail($"NativeAOT binary was not found at '{dllPath}' while PGR_REQUIRE_AOT_DLL=1.");
            }

            return;
        }

        nint moduleHandle = NativeLibrary.Load(dllPath);
        nint tryGetApiExportAddr = NativeLibrary.GetExport(moduleHandle, "TryGetApiExport");
        var tryGetApiExport = (delegate* unmanaged[Cdecl]<char*, void**, int>)tryGetApiExportAddr;

        void* getPluginPtr = null;
        void* freePluginPtr = null;
        fixed (char* getPluginName = "GetPlugin")
        {
            Assert.Equal(0, tryGetApiExport(getPluginName, &getPluginPtr));
        }

        fixed (char* freePluginName = "FreePlugin")
        {
            Assert.Equal(0, tryGetApiExport(freePluginName, &freePluginPtr));
        }

        var getPlugin = (delegate* unmanaged[Cdecl]<nint>)getPluginPtr;
        var freePlugin = (delegate* unmanaged[Cdecl]<void>)freePluginPtr;

        string tempDir = Path.Combine(Path.GetTempPath(), $"pgr-aot-json-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "PGR_Data"));
        File.WriteAllBytes(Path.Combine(tempDir, "PGR.exe"), [0x4D, 0x5A]);

        try
        {
            nint pluginUnknown = getPlugin();
            Assert.NotEqual(nint.Zero, pluginUnknown);

            IPlugin plugin = ComInterfaceMarshaller<IPlugin>.ConvertToManaged((void*)pluginUnknown)!;
            Marshal.Release(pluginUnknown);

            plugin.GetPresetConfig(0, out IPluginPresetConfig preset);
            preset.comGet_GameManager(out IGameManager? gm);
            Assert.NotNull(gm);

            gm.SetGamePath(tempDir);
            var written = new GameVersion(4, 9, 1, 0);
            gm.SetCurrentGameVersion(in written);
            gm.SaveConfig();

            Assert.True(File.Exists(Path.Combine(tempDir, "launcherDownloadConfig.json")));

            gm.LoadConfig();
            gm.GetCurrentGameVersion(out GameVersion loaded);
            Assert.Equal(written, loaded);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            freePlugin();
        }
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
