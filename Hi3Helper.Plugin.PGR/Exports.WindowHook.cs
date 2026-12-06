using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Utils;

namespace Hi3Helper.Plugin.PGR;

public partial class Exports
{
    private const int GwlStyle = -16;
    private const nint WsMaximizeBox = 0x00010000;
    private const nint WsThickFrame = 0x00040000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    // Intentionally style-only (WS_THICKFRAME | WS_MAXIMIZEBOX): width/height are ignored so Unity keeps owning window sizing.
    protected override (bool, Task<bool>) StartResizableWindowHookCoreAsync(
        GameManagerExtension.RunGameFromGameManagerContext context,
        string? executableName,
        int? height,
        int? width,
        string? executableDirectory,
        CancellationToken token)
    {
        string? targetDir = string.IsNullOrWhiteSpace(executableDirectory)
            ? TryGetInstallDirectory(context)
            : executableDirectory.Trim();

        if (string.IsNullOrWhiteSpace(targetDir) || !OperatingSystem.IsWindows())
        {
            return (true, Task.FromResult(false));
        }

        return (true, MaintainResizableWindowStyleAsync(targetDir, executableName, token));
    }

    [SupportedOSPlatform("windows")]
    private static async Task<bool> MaintainResizableWindowStyleAsync(
        string installDir,
        string? executableName,
        CancellationToken token)
    {
        LaunchTrackerState state = GetLaunchState(installDir);
        bool sawRunningProcess = false;
        int emptyPollCount = 0;

        while (!token.IsCancellationRequested)
        {
            IReadOnlyList<Process> processes = PgrProcessTracker.FindRunningPgrProcesses(installDir, executableName);
            try
            {
                if (processes.Count > 0)
                {
                    sawRunningProcess = true;
                    emptyPollCount = 0;

                    foreach (Process process in processes)
                    {
                        nint hwnd = TryGetMainWindowHandleSafe(process);
                        if (hwnd == nint.Zero)
                        {
                            continue;
                        }

                        EnsureResizableStyle(hwnd);
                    }
                }
                else if (!state.IsGameLaunching)
                {
                    emptyPollCount++;
                    if (sawRunningProcess || emptyPollCount >= 10)
                    {
                        return true;
                    }
                }
            }
            finally
            {
                DisposeAllProcesses(processes);
            }

            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }

        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureResizableStyle(nint hwnd)
    {
        nint currentStyle = GetWindowLongPtrW(hwnd, GwlStyle);
        if (currentStyle == nint.Zero)
        {
            return;
        }

        nint desiredStyle = currentStyle | WsThickFrame | WsMaximizeBox;
        if (desiredStyle == currentStyle)
        {
            return;
        }

        _ = SetWindowLongPtrW(hwnd, GwlStyle, desiredStyle);
        _ = SetWindowPos(
            hwnd,
            nint.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    private static nint TryGetMainWindowHandleSafe(Process process)
    {
        try
        {
            return process.MainWindowHandle;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return nint.Zero;
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
