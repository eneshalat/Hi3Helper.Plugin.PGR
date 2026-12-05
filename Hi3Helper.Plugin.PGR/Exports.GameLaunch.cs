using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Utility;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Management.PresetConfig;
using Hi3Helper.Plugin.PGR.Utils;
using Microsoft.Extensions.Logging;

namespace Hi3Helper.Plugin.PGR;

public partial class Exports
{
    internal sealed class LaunchTrackerState
    {
        private readonly Lock _lock = new();
        private bool _isGameLaunching;
        private DateTime _lastStartTime;

        public bool IsGameLaunching
        {
            get
            {
                lock (_lock)
                {
                    return _isGameLaunching;
                }
            }
        }

        public DateTime LastStartTime
        {
            get
            {
                lock (_lock)
                {
                    return _lastStartTime;
                }
            }
        }

        public void BeginLaunch(DateTime startTime)
        {
            lock (_lock)
            {
                _isGameLaunching = true;
                _lastStartTime = startTime;
            }
        }

        public void UpdateStartTime(DateTime startTime)
        {
            lock (_lock)
            {
                if (startTime != default)
                {
                    _lastStartTime = startTime;
                }
            }
        }

        public void EndLaunch()
        {
            lock (_lock)
            {
                _isGameLaunching = false;
            }
        }
    }

    private static readonly ConcurrentDictionary<string, LaunchTrackerState> LaunchStates =
        new(StringComparer.OrdinalIgnoreCase);

    protected override (bool, Task<bool>) LaunchGameFromGameManagerCoreAsync(
        GameManagerExtension.RunGameFromGameManagerContext context,
        string? startArgument,
        bool isRunBoosted,
        ProcessPriorityClass processPriority,
        CancellationToken token)
    {
        string? installDir = TryGetInstallDirectory(context);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            LogLaunchWarning("Cannot launch PGR: game install directory is not set.");
            return (true, Task.FromResult(false));
        }

        string? customArgs = null;
        if (TryGetPgrPreset(context.PresetConfig) is PgrPresetConfigBase pgrPreset)
        {
            PgrPresetUserSettings settings = pgrPreset.SettingsStore.GetPresetSettings(pgrPreset.Region.ProfileName);
            customArgs = settings.CustomLaunchArguments;
        }

        string mergedArgs = PgrProcessTracker.MergeLaunchArguments(startArgument, customArgs);
        return (true, LaunchInternalAsync(installDir, mergedArgs, isRunBoosted, processPriority, token));
    }

    protected override bool IsGameRunningCore(
        GameManagerExtension.RunGameFromGameManagerContext context,
        out bool isGameRunning,
        out DateTime gameStartTime)
    {
        string? installDir = TryGetInstallDirectory(context);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            isGameRunning = false;
            gameStartTime = default;
            return true;
        }

        LaunchTrackerState state = GetLaunchState(installDir);
        if (state.IsGameLaunching)
        {
            isGameRunning = true;
            gameStartTime = state.LastStartTime == default ? DateTime.Now : state.LastStartTime;
            return true;
        }

        IReadOnlyList<Process> processes = PgrProcessTracker.FindRunningPgrProcesses(installDir);
        try
        {
            if (processes.Count == 0)
            {
                isGameRunning = false;
                gameStartTime = default;
                return true;
            }

            isGameRunning = true;
            gameStartTime = TryGetEarliestStartTime(processes, state.LastStartTime);
            return true;
        }
        finally
        {
            DisposeAllProcesses(processes);
        }
    }

    protected override (bool, Task<bool>) WaitRunningGameCoreAsync(
        GameManagerExtension.RunGameFromGameManagerContext context,
        CancellationToken token)
    {
        string? installDir = TryGetInstallDirectory(context);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            return (true, Task.FromResult(false));
        }

        return (true, WaitRunningGameInternalAsync(installDir, token));
    }

    protected override bool KillRunningGameCore(
        GameManagerExtension.RunGameFromGameManagerContext context,
        out bool wasGameRunning,
        out DateTime gameStartTime)
    {
        string? installDir = TryGetInstallDirectory(context);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            wasGameRunning = false;
            gameStartTime = default;
            return true;
        }

        LaunchTrackerState state = GetLaunchState(installDir);
        IReadOnlyList<Process> processes = PgrProcessTracker.FindRunningPgrProcesses(installDir);

        try
        {
            if (processes.Count == 0)
            {
                wasGameRunning = false;
                gameStartTime = default;
                return true;
            }

            wasGameRunning = true;
            gameStartTime = TryGetEarliestStartTime(processes, state.LastStartTime);

            foreach (Process process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: false);
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    LogLaunchWarning(ex, "Failed to kill PGR.exe process {0}; it may be elevated or already exited.", process.Id);
                }
            }

            return true;
        }
        finally
        {
            state.EndLaunch();
            DisposeAllProcesses(processes);
        }
    }

    private static async Task<bool> LaunchInternalAsync(
        string installDir,
        string arguments,
        bool isRunBoosted,
        ProcessPriorityClass processPriority,
        CancellationToken token)
    {
        string normalizedDir = Path.GetFullPath(installDir);
        string executablePath = Path.Combine(normalizedDir, "PGR.exe");
        if (!File.Exists(executablePath))
        {
            LogLaunchWarning("Cannot launch PGR: executable '{0}' does not exist.", executablePath);
            return false;
        }

        LaunchTrackerState state = GetLaunchState(normalizedDir);
        state.BeginLaunch(DateTime.Now);

        Process? launchedProcess = null;
        try
        {
            token.ThrowIfCancellationRequested();

            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = normalizedDir,
                Arguments = arguments,
                UseShellExecute = true
            };

            launchedProcess = Process.Start(startInfo);
            if (launchedProcess is not null)
            {
                state.UpdateStartTime(TryGetStartTimeSafe(launchedProcess, state.LastStartTime));

                if (isRunBoosted || processPriority != ProcessPriorityClass.Normal)
                {
                    try
                    {
                        launchedProcess.PriorityClass = processPriority;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        LogLaunchWarning(ex, "Could not set process priority '{0}' on PGR.exe (possible UIPI elevation boundary).", processPriority);
                    }
                }
            }

            // Allow brief startup/ACE handoff window before clearing _isGameLaunching so IsGameRunning/WaitRunningGame don't miss re-spawned PGR.exe.
            DateTime handoffDeadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < handoffDeadline && !token.IsCancellationRequested)
            {
                IReadOnlyList<Process> running = PgrProcessTracker.FindRunningPgrProcesses(normalizedDir);
                bool hasRunning = running.Count > 0;
                DisposeAllProcesses(running);

                if (hasRunning)
                {
                    break;
                }

                await Task.Delay(250, token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            LogLaunchWarning(ex, "Failed to launch PGR executable '{0}'.", executablePath);
            return false;
        }
        finally
        {
            launchedProcess?.Dispose();
            state.EndLaunch();
        }
    }

    private static async Task<bool> WaitRunningGameInternalAsync(string installDir, CancellationToken token)
    {
        string normalizedDir = Path.GetFullPath(installDir);
        LaunchTrackerState state = GetLaunchState(normalizedDir);

        while (!token.IsCancellationRequested)
        {
            if (state.IsGameLaunching)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                continue;
            }

            IReadOnlyList<Process> processes = PgrProcessTracker.FindRunningPgrProcesses(normalizedDir);
            if (processes.Count == 0)
            {
                return true;
            }

            Process target = processes[0];
            try
            {
                await target.WaitForExitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // UIPI access denied on elevated PGR.exe handle; fall back to polling.
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            finally
            {
                DisposeAllProcesses(processes);
            }
        }

        return false;
    }

    internal static LaunchTrackerState GetLaunchState(string installDir)
    {
        string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir.Trim()));
        return LaunchStates.GetOrAdd(key, static _ => new LaunchTrackerState());
    }

    private static DateTime TryGetEarliestStartTime(IReadOnlyList<Process> processes, DateTime fallback)
    {
        DateTime earliest = DateTime.MaxValue;
        foreach (Process process in processes)
        {
            DateTime candidate = TryGetStartTimeSafe(process, default);
            if (candidate != default && candidate < earliest)
            {
                earliest = candidate;
            }
        }

        if (earliest != DateTime.MaxValue)
        {
            return earliest;
        }

        return fallback == default ? DateTime.Now : fallback;
    }

    private static DateTime TryGetStartTimeSafe(Process process, DateTime fallback)
    {
        try
        {
            return process.StartTime;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return fallback;
        }
    }

    private static void DisposeAllProcesses(IReadOnlyList<Process> processes)
    {
        foreach (Process process in processes)
        {
            process.Dispose();
        }
    }

    private static void LogLaunchWarning(string message, params object?[] args)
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

    private static void LogLaunchWarning(Exception exception, string message, params object?[] args)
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
