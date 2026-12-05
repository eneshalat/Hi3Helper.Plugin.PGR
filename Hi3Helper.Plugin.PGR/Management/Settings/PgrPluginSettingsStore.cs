using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.PGR.Management.Api;
using Microsoft.Extensions.Logging;

namespace Hi3Helper.Plugin.PGR.Management.Settings;

internal sealed class PgrPluginSettingsStore
{
    private const string SettingsFileName = "pgr-plugin-settings.json";

    private readonly Lock _syncLock = new();
    private readonly string _settingsDirectory;

    public string SettingsFilePath { get; }

    public PgrPluginSettingsStore(string? directoryOverride = null)
    {
        _settingsDirectory = string.IsNullOrWhiteSpace(directoryOverride)
            ? (SharedStaticV1Ext.CurrentPluginDirectory ?? AppContext.BaseDirectory)
            : directoryOverride;

        SettingsFilePath = Path.Combine(_settingsDirectory, SettingsFileName);
    }

    public PgrPresetUserSettings GetPresetSettings(string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

        lock (_syncLock)
        {
            PgrPluginSettingsDocument document = LoadDocumentUnlocked();
            if (TryGetCaseInsensitive(document.Presets, profileName, out PgrPresetUserSettings? existing) && existing is not null)
            {
                return existing.Clone();
            }

            return new PgrPresetUserSettings();
        }
    }

    public void SavePresetSettings(string profileName, PgrPresetUserSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        ArgumentNullException.ThrowIfNull(settings);

        lock (_syncLock)
        {
            PgrPluginSettingsDocument document = LoadDocumentUnlocked();
            var normalizedPresets = new Dictionary<string, PgrPresetUserSettings>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, PgrPresetUserSettings> pair in document.Presets)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                {
                    normalizedPresets[pair.Key] = pair.Value;
                }
            }

            normalizedPresets[profileName] = settings.Clone();
            document.Presets = normalizedPresets;

            Directory.CreateDirectory(_settingsDirectory);
            string tempPath = Path.Combine(_settingsDirectory, $"{SettingsFileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(
                    document,
                    PgrJsonContext.Default.PgrPluginSettingsDocument);

                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(serialized, 0, serialized.Length);
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, SettingsFilePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private PgrPluginSettingsDocument LoadDocumentUnlocked()
    {
        if (!File.Exists(SettingsFilePath))
        {
            return new PgrPluginSettingsDocument();
        }

        try
        {
            byte[] rawBytes = File.ReadAllBytes(SettingsFilePath);
            if (rawBytes.Length == 0)
            {
                LogWarning("Settings file '{0}' is empty; reverting to defaults.", SettingsFilePath);
                return new PgrPluginSettingsDocument();
            }

            PgrPluginSettingsDocument? parsed = JsonSerializer.Deserialize(
                rawBytes,
                PgrJsonContext.Default.PgrPluginSettingsDocument);

            if (parsed is null)
            {
                LogWarning("Settings file '{0}' deserialized to null; reverting to defaults.", SettingsFilePath);
                return new PgrPluginSettingsDocument();
            }

            parsed.Presets ??= new Dictionary<string, PgrPresetUserSettings>(StringComparer.OrdinalIgnoreCase);
            return parsed;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            LogWarning(ex, "Failed to read or parse settings file '{0}'; reverting to defaults.", SettingsFilePath);
            return new PgrPluginSettingsDocument();
        }
    }

    private static bool TryGetCaseInsensitive(
        Dictionary<string, PgrPresetUserSettings> presets,
        string profileName,
        out PgrPresetUserSettings? settings)
    {
        if (presets.TryGetValue(profileName, out settings))
        {
            return true;
        }

        foreach (KeyValuePair<string, PgrPresetUserSettings> pair in presets)
        {
            if (string.Equals(pair.Key, profileName, StringComparison.OrdinalIgnoreCase))
            {
                settings = pair.Value;
                return true;
            }
        }

        settings = null;
        return false;
    }

    private static void LogWarning(string message, params object?[] args)
    {
        try
        {
            SharedStatic.InstanceLogger?.LogWarning(message, args);
        }
        catch
        {
        }
    }

    private static void LogWarning(Exception exception, string message, params object?[] args)
    {
        try
        {
            SharedStatic.InstanceLogger?.LogWarning(exception, message, args);
        }
        catch
        {
        }
    }
}
