using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hi3Helper.Plugin.PGR.Utils;

internal static partial class PgrProcessTracker
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly string[] ExactAceHelperNames =
    [
        "ACE-Service64",
        "ACE-Setup64",
        "SGuard64",
        "SGuardSvc64"
    ];

    public static bool IsAceHelperProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        string normalized = NormalizeProcessName(processName);
        foreach (string exact in ExactAceHelperNames)
        {
            if (string.Equals(normalized, exact, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return normalized.StartsWith("AntiCheatExpert", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesGameExecutable(
        string? processName,
        string? processImagePath,
        string expectedExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(processName) ||
            string.IsNullOrWhiteSpace(expectedExecutablePath) ||
            IsAceHelperProcessName(processName))
        {
            return false;
        }

        string normalizedExpectedPath;
        try
        {
            normalizedExpectedPath = Path.GetFullPath(expectedExecutablePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(processImagePath))
        {
            try
            {
                string normalizedImagePath = Path.GetFullPath(processImagePath);
                return string.Equals(normalizedImagePath, normalizedExpectedPath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        string expectedProcessName = NormalizeProcessName(Path.GetFileName(normalizedExpectedPath));
        if (string.IsNullOrEmpty(expectedProcessName))
        {
            return false;
        }

        string normalizedProcessName = NormalizeProcessName(processName);
        return string.Equals(normalizedProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase);
    }

    public static string MergeLaunchArguments(string? collapseArguments, string? userCustomArguments)
    {
        string? left = string.IsNullOrWhiteSpace(collapseArguments) ? null : collapseArguments.Trim();
        string? right = string.IsNullOrWhiteSpace(userCustomArguments) ? null : userCustomArguments.Trim();

        if (left is null && right is null)
        {
            return string.Empty;
        }

        if (left is null)
        {
            return right!;
        }

        if (right is null)
        {
            return left;
        }

        return $"{left} {right}";
    }

    public static IReadOnlyList<Process> FindRunningPgrProcesses(string? installDirectory, string? executableName = null)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return [];
        }

        string exeFileName = NormalizeExecutableFileName(executableName);
        if (IsAceHelperProcessName(exeFileName))
        {
            return [];
        }

        string expectedExecutablePath;
        try
        {
            expectedExecutablePath = Path.GetFullPath(Path.Combine(installDirectory.Trim(), exeFileName));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return [];
        }

        Process[] candidates = Process.GetProcessesByName(NormalizeProcessName(exeFileName));
        var matched = new List<Process>();

        foreach (Process candidate in candidates)
        {
            bool keep = false;
            try
            {
                if (IsProcessExitedSafe(candidate))
                {
                    continue;
                }

                string? imagePath = TryGetProcessImagePath(candidate);
                if (MatchesGameExecutable(candidate.ProcessName, imagePath, expectedExecutablePath))
                {
                    matched.Add(candidate);
                    keep = true;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
            }
            finally
            {
                if (!keep)
                {
                    candidate.Dispose();
                }
            }
        }

        return matched;
    }

    private static string NormalizeExecutableFileName(string? executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return "PGR.exe";
        }

        string fileName = Path.GetFileName(executableName.Trim());
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "PGR.exe";
        }

        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? fileName
            : $"{fileName}.exe";
    }

    private static string NormalizeProcessName(string processName)
    {
        string trimmed = processName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed[..^4];
        }

        return trimmed;
    }

    private static bool IsProcessExitedSafe(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? TryGetProcessImagePath(Process process)
    {
        try
        {
            string? mainModulePath = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(mainModulePath))
            {
                return mainModulePath;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return TryQueryFullProcessImageNameWindows(process.Id);
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string? TryQueryFullProcessImageNameWindows(int processId)
    {
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == nint.Zero)
        {
            return null;
        }

        try
        {
            char[] buffer = new char[1024];
            uint size = (uint)buffer.Length;
            fixed (char* bufferPtr = buffer)
            {
                if (QueryFullProcessImageNameW(handle, 0, bufferPtr, ref size) && size > 0)
                {
                    return new string(buffer, 0, (int)size);
                }
            }

            return null;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
