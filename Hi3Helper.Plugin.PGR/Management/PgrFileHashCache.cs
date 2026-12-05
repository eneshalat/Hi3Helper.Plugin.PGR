using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.PGR.Management.Api;
using Hi3Helper.Plugin.PGR.Utils;
using Microsoft.Extensions.Logging;

namespace Hi3Helper.Plugin.PGR.Management;

internal sealed class PgrFileHashCache
{
    private readonly Lock _syncLock = new();
    private readonly string _cacheDirectory;
    private readonly Dictionary<string, PgrFileHashCacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public string CacheFilePath { get; }

    public PgrFileHashCache(string profileName, string? cacheDirectoryOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        if (profileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Invalid profile name for hash cache: '{profileName}'.", nameof(profileName));
        }

        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectoryOverride)
            ? (SharedStaticV1Ext.CurrentPluginDirectory ?? AppContext.BaseDirectory)
            : cacheDirectoryOverride;

        CacheFilePath = Path.Combine(_cacheDirectory, $"hash-cache-{profileName}.json");
    }

    public void Load()
    {
        lock (_syncLock)
        {
            _entries.Clear();

            if (!File.Exists(CacheFilePath))
            {
                return;
            }

            try
            {
                byte[] rawBytes = File.ReadAllBytes(CacheFilePath);
                if (rawBytes.Length == 0)
                {
                    LogWarning("Hash cache file '{0}' is empty; starting with an empty cache.", CacheFilePath);
                    return;
                }

                PgrFileHashCacheDocument? document = JsonSerializer.Deserialize(
                    rawBytes,
                    PgrJsonContext.Default.PgrFileHashCacheDocument);

                if (document is null)
                {
                    LogWarning("Hash cache file '{0}' deserialized to null; starting with an empty cache.", CacheFilePath);
                    return;
                }

                if (document.Entries is null)
                {
                    return;
                }

                foreach (KeyValuePair<string, PgrFileHashCacheEntry> pair in document.Entries)
                {
                    if (pair.Value is null || string.IsNullOrWhiteSpace(pair.Value.Md5))
                    {
                        continue;
                    }

                    try
                    {
                        string normalizedKey = SafePathValidator.NormalizeRelativeKey(pair.Key);
                        _entries[normalizedKey] = new PgrFileHashCacheEntry
                        {
                            Size = pair.Value.Size,
                            LastWriteTimeUtcTicks = pair.Value.LastWriteTimeUtcTicks,
                            Md5 = pair.Value.Md5.Trim()
                        };
                    }
                    catch (InvalidDataException ex)
                    {
                        LogWarning(ex, "Skipping unsafe hash cache entry key '{0}'.", pair.Key);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _entries.Clear();
                LogWarning(ex, "Failed to read or parse hash cache file '{0}'; recovering with an empty cache.", CacheFilePath);
            }
        }
    }

    public void Save()
    {
        lock (_syncLock)
        {
            Directory.CreateDirectory(_cacheDirectory);

            var document = new PgrFileHashCacheDocument
            {
                Entries = new Dictionary<string, PgrFileHashCacheEntry>(_entries.Count, StringComparer.OrdinalIgnoreCase)
            };

            foreach (KeyValuePair<string, PgrFileHashCacheEntry> pair in _entries)
            {
                document.Entries[pair.Key] = new PgrFileHashCacheEntry
                {
                    Size = pair.Value.Size,
                    LastWriteTimeUtcTicks = pair.Value.LastWriteTimeUtcTicks,
                    Md5 = pair.Value.Md5
                };
            }

            string fileName = Path.GetFileName(CacheFilePath);
            string tempPath = Path.Combine(_cacheDirectory, $"{fileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(
                    document,
                    PgrJsonContext.Default.PgrFileHashCacheDocument);

                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(utf8, 0, utf8.Length);
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, CacheFilePath, overwrite: true);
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

    public bool TryGetVerifiedMd5(string relativeKey, long size, long lastWriteTimeUtcTicks, out string md5)
    {
        string normalizedKey = SafePathValidator.NormalizeRelativeKey(relativeKey);

        lock (_syncLock)
        {
            if (_entries.TryGetValue(normalizedKey, out PgrFileHashCacheEntry? entry) &&
                entry is not null &&
                entry.Size == size &&
                entry.LastWriteTimeUtcTicks == lastWriteTimeUtcTicks &&
                !string.IsNullOrWhiteSpace(entry.Md5))
            {
                md5 = entry.Md5;
                return true;
            }
        }

        md5 = string.Empty;
        return false;
    }

    public void SetVerifiedMd5(string relativeKey, long size, long lastWriteTimeUtcTicks, string md5)
    {
        string normalizedKey = SafePathValidator.NormalizeRelativeKey(relativeKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(md5);

        lock (_syncLock)
        {
            _entries[normalizedKey] = new PgrFileHashCacheEntry
            {
                Size = size,
                LastWriteTimeUtcTicks = lastWriteTimeUtcTicks,
                Md5 = md5.Trim().ToLowerInvariant()
            };
        }
    }

    public void Remove(string relativeKey)
    {
        string normalizedKey = SafePathValidator.NormalizeRelativeKey(relativeKey);

        lock (_syncLock)
        {
            _entries.Remove(normalizedKey);
        }
    }

    public void Clear()
    {
        lock (_syncLock)
        {
            _entries.Clear();
        }
    }

    public IReadOnlyCollection<string> GetAllTrackedKeys()
    {
        lock (_syncLock)
        {
            return [.. _entries.Keys];
        }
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
