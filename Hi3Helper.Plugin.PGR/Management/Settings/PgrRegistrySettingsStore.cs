using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Threading;
using Hi3Helper.Plugin.PGR.Utils;
using Microsoft.Win32;

namespace Hi3Helper.Plugin.PGR.Management.Settings;

internal sealed record PgrDisplayRegistrySnapshot(
    string? DisplayMode,
    int? Width,
    int? Height,
    bool? VSyncEnabled,
    int? FpsLimitRaw,
    int? MonitorIndex);

internal sealed class PgrDisplayWriteRequest
{
    public string? DisplayMode { get; set; }
    public int? ResolutionWidth { get; set; }
    public int? ResolutionHeight { get; set; }
    public bool? VSyncEnabled { get; set; }
    public int? FpsLimitIndex { get; set; }
    public int? MonitorIndex { get; set; }

    public bool HasAnyChanges =>
        DisplayMode is not null ||
        (ResolutionWidth > 0 && ResolutionHeight > 0) ||
        VSyncEnabled.HasValue ||
        FpsLimitIndex.HasValue ||
        MonitorIndex.HasValue;
}

internal interface IPgrPlayerPrefsStore
{
    PgrDisplayRegistrySnapshot ReadDisplaySettings();
    void WriteDisplaySettings(PgrDisplayWriteRequest request);
}

internal sealed class PgrWindowsPlayerPrefsStore : IPgrPlayerPrefsStore
{
    internal const string DefaultSubKeyPath = @"Software\kurogame\PGR";

    internal const string DisplayModeExclusiveFullscreen = "exclusive_fullscreen";
    internal const string DisplayModeBorderless = "borderless";
    internal const string DisplayModeWindowed = "windowed";

    private const string FullscreenModeValueName = "Screenmanager Fullscreen mode_h3630240806";
    private const string FullscreenModeDefaultValueName = "Screenmanager Fullscreen mode Default_h401710285";
    private const string LastFullScreenValueName = "LastFullScreen_h577202448";
    private const string LastFullScreenModeValueName = "LastFullScreenMode_h1799216915";
    private const string LastNoFrameValueName = "LastNoFrame_h2103166099";

    private const string ResolutionWidthValueName = "Screenmanager Resolution Width_h182942802";
    private const string ResolutionWidthDefaultValueName = "Screenmanager Resolution Width Default_h680557497";
    private const string ResolutionWindowWidthValueName = "Screenmanager Resolution Window Width_h2524650974";

    private const string ResolutionHeightValueName = "Screenmanager Resolution Height_h2627697771";
    private const string ResolutionHeightDefaultValueName = "Screenmanager Resolution Height Default_h1380706816";
    private const string ResolutionWindowHeightValueName = "Screenmanager Resolution Window Height_h1684712807";

    private const string ResolutionUseNativeValueName = "Screenmanager Resolution Use Native_h1405027254";
    private const string ResolutionUseNativeDefaultValueName = "Screenmanager Resolution Use Native Default_h1405981789";

    private const string LastResolutionValueName = "LastResolution_h1893709025";
    private const string LastScreenValueName = "LastScreen_h2228486371";

    private const string UnitySelectMonitorValueName = "UnitySelectMonitor_h17969598";
    private const string UseVSyncValueName = "UseVSync_h265078935";
    private const string HighFrameRateValueName = "___X_HIGH_FRAME_RATE___h351278316";
    private const string BigWorldHighFrameRateValueName = "___X_BIGWORLD_HIGH_FRAME_RATE___h4279863933";

    private static readonly PgrDisplayRegistrySnapshot EmptySnapshot = new(null, null, null, null, null, null);

    private readonly Lock _syncLock = new();
    private readonly string _subKeyPath;

    public PgrWindowsPlayerPrefsStore(string? subKeyPathOverride = null)
    {
        _subKeyPath = string.IsNullOrWhiteSpace(subKeyPathOverride)
            ? DefaultSubKeyPath
            : subKeyPathOverride;
    }

    public PgrDisplayRegistrySnapshot ReadDisplaySettings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return EmptySnapshot;
        }

        return ReadDisplaySettingsWindows();
    }

    public void WriteDisplaySettings(PgrDisplayWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.HasAnyChanges || !OperatingSystem.IsWindows())
        {
            return;
        }

        WriteDisplaySettingsWindows(request);
    }

    [SupportedOSPlatform("windows")]
    private PgrDisplayRegistrySnapshot ReadDisplaySettingsWindows()
    {
        lock (_syncLock)
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            RegistryKey? subKey;
            try
            {
                subKey = baseKey.OpenSubKey(_subKeyPath, writable: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                PgrLog.Warn(ex, "Failed to open PlayerPrefs registry subkey 'HKCU\\{0}'.", _subKeyPath);
                return EmptySnapshot;
            }

            if (subKey is null)
            {
                return EmptySnapshot;
            }

            using (subKey)
            {
                string? displayMode = ReadDisplayMode(subKey);

                (int? Width, int? Height) screenResolution = (
                    ReadPositiveDword(subKey, ResolutionWidthValueName),
                    ReadPositiveDword(subKey, ResolutionHeightValueName));
                (int? Width, int? Height) windowResolution = (
                    ReadPositiveDword(subKey, ResolutionWindowWidthValueName),
                    ReadPositiveDword(subKey, ResolutionWindowHeightValueName));
                (int Width, int Height)? parsedLastResolution =
                    TryReadBinaryResolution(subKey, LastResolutionValueName)
                    ?? TryReadBinaryResolution(subKey, LastScreenValueName);
                (int? Width, int? Height) lastResolution = (parsedLastResolution?.Width, parsedLastResolution?.Height);

                (int? width, int? height) = string.Equals(displayMode, DisplayModeWindowed, StringComparison.Ordinal)
                    ? ResolveResolution(windowResolution, screenResolution, lastResolution)
                    : ResolveResolution(screenResolution, windowResolution, lastResolution);

                int? rawVSync = TryReadDword(subKey, UseVSyncValueName);
                bool? vSyncEnabled = rawVSync switch
                {
                    0 => false,
                    > 0 => true,
                    _ => null
                };

                int? fpsLimitRaw = TryReadDword(subKey, HighFrameRateValueName)
                    ?? TryReadDword(subKey, BigWorldHighFrameRateValueName);

                int? rawMonitor = TryReadDword(subKey, UnitySelectMonitorValueName);
                int? monitorIndex = rawMonitor is >= 0 ? rawMonitor : null;

                return new PgrDisplayRegistrySnapshot(
                    displayMode,
                    width,
                    height,
                    vSyncEnabled,
                    fpsLimitRaw,
                    monitorIndex);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private void WriteDisplaySettingsWindows(PgrDisplayWriteRequest request)
    {
        (int FullscreenMode, int LastFullScreen, int? LastFullScreenMode, int LastNoFrame)? modeValues =
            request.DisplayMode is not null ? MapDisplayModeForWrite(request.DisplayMode) : null;

        if (request.MonitorIndex is int monitorIndex)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(monitorIndex, nameof(request));
        }

        lock (_syncLock)
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            using RegistryKey subKey = baseKey.CreateSubKey(_subKeyPath, writable: true)
                ?? throw new IOException($"Failed to open or create registry subkey 'HKCU\\{_subKeyPath}'.");

            if (modeValues is { } mode)
            {
                subKey.SetValue(FullscreenModeValueName, mode.FullscreenMode, RegistryValueKind.DWord);
                subKey.SetValue(FullscreenModeDefaultValueName, mode.FullscreenMode, RegistryValueKind.DWord);
                subKey.SetValue(LastFullScreenValueName, mode.LastFullScreen, RegistryValueKind.DWord);
                if (mode.LastFullScreenMode is int lastFullScreenMode)
                {
                    subKey.SetValue(LastFullScreenModeValueName, lastFullScreenMode, RegistryValueKind.DWord);
                }

                subKey.SetValue(LastNoFrameValueName, mode.LastNoFrame, RegistryValueKind.DWord);
            }

            if (request.ResolutionWidth is int width && width > 0 &&
                request.ResolutionHeight is int height && height > 0)
            {
                subKey.SetValue(ResolutionWidthValueName, width, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionWidthDefaultValueName, width, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionWindowWidthValueName, width, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionHeightValueName, height, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionHeightDefaultValueName, height, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionWindowHeightValueName, height, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionUseNativeValueName, 0, RegistryValueKind.DWord);
                subKey.SetValue(ResolutionUseNativeDefaultValueName, 0, RegistryValueKind.DWord);

                byte[] resolutionBytes = Encoding.UTF8.GetBytes(
                    string.Create(CultureInfo.InvariantCulture, $"{width},{height}\0"));
                subKey.SetValue(LastResolutionValueName, resolutionBytes, RegistryValueKind.Binary);
                subKey.SetValue(LastScreenValueName, resolutionBytes, RegistryValueKind.Binary);
            }

            if (request.VSyncEnabled is bool vSyncEnabled)
            {
                subKey.SetValue(UseVSyncValueName, vSyncEnabled ? 1 : 0, RegistryValueKind.DWord);
            }

            if (request.FpsLimitIndex is int fpsLimitIndex)
            {
                subKey.SetValue(HighFrameRateValueName, fpsLimitIndex, RegistryValueKind.DWord);
                subKey.SetValue(BigWorldHighFrameRateValueName, fpsLimitIndex, RegistryValueKind.DWord);
            }

            if (request.MonitorIndex is int validMonitorIndex)
            {
                subKey.SetValue(UnitySelectMonitorValueName, validMonitorIndex, RegistryValueKind.DWord);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private string? ReadDisplayMode(RegistryKey subKey)
    {
        (bool exists, int? value) = TryReadDwordWithPresence(subKey, FullscreenModeValueName);
        int? rawMode = exists ? value : TryReadDword(subKey, FullscreenModeDefaultValueName);

        return rawMode switch
        {
            0 => DisplayModeExclusiveFullscreen,
            1 => DisplayModeBorderless,
            3 => DisplayModeWindowed,
            _ => null
        };
    }

    [SupportedOSPlatform("windows")]
    private int? ReadPositiveDword(RegistryKey subKey, string valueName)
    {
        int? value = TryReadDword(subKey, valueName);
        return value is > 0 ? value : null;
    }

    [SupportedOSPlatform("windows")]
    private int? TryReadDword(RegistryKey subKey, string valueName) =>
        TryReadDwordWithPresence(subKey, valueName).Value;

    [SupportedOSPlatform("windows")]
    private (bool Exists, int? Value) TryReadDwordWithPresence(RegistryKey subKey, string valueName)
    {
        try
        {
            object? raw = subKey.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is null)
            {
                return (false, null);
            }

            if (subKey.GetValueKind(valueName) != RegistryValueKind.DWord)
            {
                return (true, null);
            }

            int? parsed = raw switch
            {
                int intValue => intValue,
                uint uintValue => unchecked((int)uintValue),
                _ => null
            };
            return (true, parsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ObjectDisposedException)
        {
            PgrLog.Warn(ex, "Failed to read registry DWORD '{0}' under 'HKCU\\{1}'.", valueName, _subKeyPath);
            return (false, null);
        }
    }

    [SupportedOSPlatform("windows")]
    private (int Width, int Height)? TryReadBinaryResolution(RegistryKey subKey, string valueName)
    {
        try
        {
            object? raw = subKey.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is not byte[] bytes || subKey.GetValueKind(valueName) != RegistryValueKind.Binary)
            {
                return null;
            }

            int nulIndex = Array.IndexOf(bytes, (byte)0);
            ReadOnlySpan<byte> span = nulIndex >= 0 ? bytes.AsSpan(0, nulIndex) : bytes.AsSpan();
            string text = Encoding.UTF8.GetString(span).Trim();
            if (text.Length == 0)
            {
                return null;
            }

            int commaIndex = text.IndexOf(',');
            if (commaIndex <= 0 || commaIndex >= text.Length - 1 || text.IndexOf(',', commaIndex + 1) >= 0)
            {
                return null;
            }

            ReadOnlySpan<char> widthSpan = text.AsSpan(0, commaIndex).Trim();
            ReadOnlySpan<char> heightSpan = text.AsSpan(commaIndex + 1).Trim();

            if (int.TryParse(widthSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width) &&
                int.TryParse(heightSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height) &&
                width > 0 &&
                height > 0)
            {
                return (width, height);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ObjectDisposedException or DecoderFallbackException)
        {
            PgrLog.Warn(ex, "Failed to read registry binary resolution '{0}' under 'HKCU\\{1}'.", valueName, _subKeyPath);
            return null;
        }
    }

    private static (int? Width, int? Height) ResolveResolution(
        (int? Width, int? Height) primary,
        (int? Width, int? Height) secondary,
        (int? Width, int? Height) tertiary)
    {
        if (primary is { Width: int pw, Height: int ph })
        {
            return (pw, ph);
        }

        if (secondary is { Width: int sw, Height: int sh })
        {
            return (sw, sh);
        }

        if (tertiary is { Width: int tw, Height: int th })
        {
            return (tw, th);
        }

        return (
            primary.Width ?? secondary.Width ?? tertiary.Width,
            primary.Height ?? secondary.Height ?? tertiary.Height);
    }

    private static (int FullscreenMode, int LastFullScreen, int? LastFullScreenMode, int LastNoFrame) MapDisplayModeForWrite(string displayMode) =>
        displayMode switch
        {
            DisplayModeExclusiveFullscreen => (0, 1, 1, 0),
            DisplayModeBorderless => (1, 1, 0, 1),
            DisplayModeWindowed => (3, 0, null, 0),
            _ => throw new ArgumentException($"Unsupported display mode '{displayMode}'.", nameof(displayMode))
        };
}
