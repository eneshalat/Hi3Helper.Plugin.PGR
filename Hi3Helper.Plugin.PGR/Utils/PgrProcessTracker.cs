using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Hi3Helper.Plugin.PGR.Management.Api;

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

    public static string BuildLaunchArguments(
        string? collapseArguments,
        PgrPresetUserSettings? settings,
        string? userCustomArguments)
    {
        List<string> userTokens = TokenizeArguments(userCustomArguments);
        LaunchConflictGroup userGroups = ScanConflictGroups(userTokens);

        List<string> rawSettingsTokens = BuildDisplaySettingTokens(settings);
        List<string> survivingSettingsTokens = StripConflictGroups(rawSettingsTokens, userGroups);
        LaunchConflictGroup survivingSettingsGroups = ScanConflictGroups(survivingSettingsTokens);

        List<string> collapseTokens = TokenizeArguments(collapseArguments);
        LaunchConflictGroup groupsToStripFromCollapse = userGroups | survivingSettingsGroups;
        List<string> survivingCollapseTokens = StripConflictGroups(collapseTokens, groupsToStripFromCollapse);

        int totalCount = survivingCollapseTokens.Count + survivingSettingsTokens.Count + userTokens.Count;
        if (totalCount == 0)
        {
            return string.Empty;
        }

        var combined = new List<string>(totalCount);
        combined.AddRange(survivingCollapseTokens);
        combined.AddRange(survivingSettingsTokens);
        combined.AddRange(userTokens);
        return string.Join(' ', combined);
    }

    public static bool IsAnyPgrProcessRunning()
    {
        Process[] candidates;
        try
        {
            candidates = Process.GetProcessesByName("PGR");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }

        try
        {
            foreach (Process candidate in candidates)
            {
                try
                {
                    if (IsAceHelperProcessName(candidate.ProcessName) || IsProcessExitedSafe(candidate))
                    {
                        continue;
                    }

                    return true;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                }
            }

            return false;
        }
        finally
        {
            foreach (Process candidate in candidates)
            {
                candidate.Dispose();
            }
        }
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

    [Flags]
    private enum LaunchConflictGroup
    {
        None = 0,
        DisplayMode = 1 << 0,
        Resolution = 1 << 1,
        Monitor = 1 << 2
    }

    private static List<string> BuildDisplaySettingTokens(PgrPresetUserSettings? settings)
    {
        var tokens = new List<string>(9);
        if (settings is null)
        {
            return tokens;
        }

        if (!string.IsNullOrWhiteSpace(settings.DisplayMode))
        {
            string mode = settings.DisplayMode.Trim();
            if (string.Equals(mode, "borderless", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add("-screen-fullscreen");
                tokens.Add("1");
                tokens.Add("-popupwindow");
            }
            else if (string.Equals(mode, "exclusive_fullscreen", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add("-screen-fullscreen");
                tokens.Add("1");
                tokens.Add("-window-mode");
                tokens.Add("exclusive");
            }
            else if (string.Equals(mode, "windowed", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add("-screen-fullscreen");
                tokens.Add("0");
            }
        }

        if (settings.ResolutionWidth is int width && width > 0 &&
            settings.ResolutionHeight is int height && height > 0)
        {
            tokens.Add("-screen-width");
            tokens.Add(width.ToString(CultureInfo.InvariantCulture));
            tokens.Add("-screen-height");
            tokens.Add(height.ToString(CultureInfo.InvariantCulture));
        }

        if (settings.MonitorIndex is int monitorIndex && monitorIndex >= 0)
        {
            tokens.Add("-monitor");
            tokens.Add(monitorIndex.ToString(CultureInfo.InvariantCulture));
        }

        return tokens;
    }

    private static List<string> TokenizeArguments(string? arguments)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return tokens;
        }

        int i = 0;
        int length = arguments.Length;
        while (i < length)
        {
            while (i < length && char.IsWhiteSpace(arguments[i]))
            {
                i++;
            }

            if (i >= length)
            {
                break;
            }

            int start = i;
            bool inQuotes = false;
            int consecutiveBackslashes = 0;

            while (i < length)
            {
                char c = arguments[i];
                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    break;
                }

                if (c == '\\')
                {
                    consecutiveBackslashes++;
                }
                else if (c == '"')
                {
                    if ((consecutiveBackslashes & 1) == 0)
                    {
                        inQuotes = !inQuotes;
                    }

                    consecutiveBackslashes = 0;
                }
                else
                {
                    consecutiveBackslashes = 0;
                }

                i++;
            }

            tokens.Add(arguments[start..i]);
        }

        return tokens;
    }

    private static LaunchConflictGroup ScanConflictGroups(IReadOnlyList<string> tokens)
    {
        LaunchConflictGroup groups = LaunchConflictGroup.None;
        int i = 0;
        while (i < tokens.Count)
        {
            if (TryClassifyConflictFlag(tokens[i], out LaunchConflictGroup group, out bool expectsValue))
            {
                groups |= group;
                i += expectsValue && HasConsumedValueToken(tokens, i) ? 2 : 1;
            }
            else
            {
                i++;
            }
        }

        return groups;
    }

    private static List<string> StripConflictGroups(IReadOnlyList<string> tokens, LaunchConflictGroup groupsToStrip)
    {
        if (tokens.Count == 0 || groupsToStrip == LaunchConflictGroup.None)
        {
            return tokens.Count == 0 ? [] : [.. tokens];
        }

        var kept = new List<string>(tokens.Count);
        int i = 0;
        while (i < tokens.Count)
        {
            string token = tokens[i];
            if (TryClassifyConflictFlag(token, out LaunchConflictGroup group, out bool expectsValue))
            {
                bool consumeValue = expectsValue && HasConsumedValueToken(tokens, i);
                if ((groupsToStrip & group) != 0)
                {
                    i += consumeValue ? 2 : 1;
                    continue;
                }

                kept.Add(token);
                if (consumeValue)
                {
                    kept.Add(tokens[i + 1]);
                    i += 2;
                }
                else
                {
                    i++;
                }
            }
            else
            {
                kept.Add(token);
                i++;
            }
        }

        return kept;
    }

    private static bool HasConsumedValueToken(IReadOnlyList<string> tokens, int flagIndex)
    {
        if (flagIndex + 1 >= tokens.Count)
        {
            return false;
        }

        string nextInspected = UnquoteForInspection(tokens[flagIndex + 1]);
        if (nextInspected.StartsWith('-') &&
            !int.TryParse(nextInspected, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        return true;
    }

    private static bool TryClassifyConflictFlag(
        string token,
        out LaunchConflictGroup group,
        out bool expectsValue)
    {
        string inspected = UnquoteForInspection(token);
        int equalsIndex = inspected.IndexOf('=');
        bool hasInlineValue = equalsIndex >= 0;
        string flagName = hasInlineValue ? inspected[..equalsIndex] : inspected;

        if (string.Equals(flagName, "-screen-fullscreen", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(flagName, "-window-mode", StringComparison.OrdinalIgnoreCase))
        {
            group = LaunchConflictGroup.DisplayMode;
            expectsValue = !hasInlineValue;
            return true;
        }

        if (string.Equals(flagName, "-popupwindow", StringComparison.OrdinalIgnoreCase))
        {
            group = LaunchConflictGroup.DisplayMode;
            expectsValue = false;
            return true;
        }

        if (string.Equals(flagName, "-screen-width", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(flagName, "-screen-height", StringComparison.OrdinalIgnoreCase))
        {
            group = LaunchConflictGroup.Resolution;
            expectsValue = !hasInlineValue;
            return true;
        }

        if (string.Equals(flagName, "-monitor", StringComparison.OrdinalIgnoreCase))
        {
            group = LaunchConflictGroup.Monitor;
            expectsValue = !hasInlineValue;
            return true;
        }

        group = LaunchConflictGroup.None;
        expectsValue = false;
        return false;
    }

    private static string UnquoteForInspection(string token) =>
        token.Contains('"') ? token.Replace("\"", string.Empty, StringComparison.Ordinal) : token;
}
