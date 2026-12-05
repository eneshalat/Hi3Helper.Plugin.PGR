using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Hi3Helper.Plugin.PGR.Utils;

internal static class UnityVersionReader
{
    private const int MinEngineMajorThreshold = 2017;
    private const int MaxCandidateVersionBytes = 32;
    private const int ForwardScanWindowBytes = 1024;
    private const int BackwardScanWindowBytes = 512;

    private static readonly byte[] MarkerKuroGameLower = "kurogame"u8.ToArray();
    private static readonly byte[] MarkerPgrUpper = "PGR"u8.ToArray();
    private static readonly byte[] MarkerPunishing = "Punishing"u8.ToArray();
    private static readonly byte[] MarkerZhanshuang = Encoding.UTF8.GetBytes("战双");

    public static string? DetectInstalledVersion(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        return TryReadLauncherDownloadConfigVersion(installDirectory)
            ?? TryReadRootVersionJson(installDirectory)
            ?? TryReadUnityGlobalGameManagersVersion(installDirectory);
    }

    public static string? TryReadLauncherDownloadConfigVersion(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        string configPath = Path.Combine(installDirectory, "launcherDownloadConfig.json");
        if (!File.Exists(configPath))
        {
            return null;
        }

        try
        {
            byte[] jsonBytes = File.ReadAllBytes(configPath);
            using JsonDocument document = JsonDocument.Parse(jsonBytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (TryGetJsonVersionProperty(document.RootElement, "version", out string? version))
            {
                return version;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return null;
    }

    public static string? TryReadRootVersionJson(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        string versionPath = Path.Combine(installDirectory, "version.json");
        if (!File.Exists(versionPath))
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(versionPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetJsonVersionProperty(document.RootElement, "package_version", out string? jsonVersion))
            {
                return jsonVersion;
            }
        }
        catch (JsonException)
        {
            // Kuro's version.json commonly uses unquoted syntax: {package_version:4.9.1}
        }

        return TryParseUnquotedPackageVersion(text);
    }

    public static string? TryReadUnityGlobalGameManagersVersion(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            return null;
        }

        string managersPath = Path.Combine(installDirectory, "PGR_Data", "globalgamemanagers");
        if (!File.Exists(managersPath))
        {
            return null;
        }

        byte[] data;
        try
        {
            data = File.ReadAllBytes(managersPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (data.Length < 16)
        {
            return null;
        }

        ReadOnlySpan<byte> span = data;
        return ScanAroundMarkers(span, MarkerKuroGameLower, asciiCaseInsensitive: true)
            ?? ScanAroundMarkers(span, MarkerPunishing, asciiCaseInsensitive: true)
            ?? ScanAroundMarkers(span, MarkerPgrUpper, asciiCaseInsensitive: true)
            ?? ScanAroundMarkers(span, MarkerZhanshuang, asciiCaseInsensitive: false);
    }

    private static bool TryGetJsonVersionProperty(JsonElement root, string propertyName, out string? version)
    {
        version = null;

        if (root.TryGetProperty(propertyName, out JsonElement directProp) &&
            directProp.ValueKind == JsonValueKind.String)
        {
            return TryValidateNumericVersionToken(directProp.GetString(), out version);
        }

        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String)
            {
                return TryValidateNumericVersionToken(property.Value.GetString(), out version);
            }
        }

        return false;
    }

    private static string? TryParseUnquotedPackageVersion(string text)
    {
        const string key = "package_version";
        int keyIndex = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        while (keyIndex >= 0)
        {
            if (keyIndex > 0 && (char.IsLetterOrDigit(text[keyIndex - 1]) || text[keyIndex - 1] == '_'))
            {
                keyIndex = text.IndexOf(key, keyIndex + key.Length, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            int pos = keyIndex + key.Length;
            while (pos < text.Length && (text[pos] == '"' || text[pos] == '\'' || char.IsWhiteSpace(text[pos])))
            {
                pos++;
            }

            if (pos < text.Length && text[pos] == ':')
            {
                pos++;
                while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                {
                    pos++;
                }

                char quote = '\0';
                if (pos < text.Length && (text[pos] == '"' || text[pos] == '\''))
                {
                    quote = text[pos];
                    pos++;
                }

                int start = pos;
                while (pos < text.Length)
                {
                    char c = text[pos];
                    if (quote != '\0')
                    {
                        if (c == quote)
                        {
                            break;
                        }
                    }
                    else if (c is ',' or '}' || char.IsWhiteSpace(c))
                    {
                        break;
                    }

                    pos++;
                }

                if (pos > start)
                {
                    string candidate = text[start..pos].Trim();
                    if (TryValidateNumericVersionToken(candidate, out string? validated))
                    {
                        return validated;
                    }
                }
            }

            keyIndex = text.IndexOf(key, keyIndex + key.Length, StringComparison.OrdinalIgnoreCase);
        }

        return null;
    }

    private static string? ScanAroundMarkers(ReadOnlySpan<byte> data, ReadOnlySpan<byte> marker, bool asciiCaseInsensitive)
    {
        int searchStart = 0;
        while (searchStart <= data.Length - marker.Length)
        {
            int markerIndex = FindMarker(data[searchStart..], marker, asciiCaseInsensitive);
            if (markerIndex < 0)
            {
                break;
            }

            int absoluteMarker = searchStart + markerIndex;

            int forwardEnd = Math.Min(data.Length, absoluteMarker + ForwardScanWindowBytes);
            string? foundForward = ScanRangeForUnityBundleVersion(data, absoluteMarker, forwardEnd);
            if (foundForward is not null)
            {
                return foundForward;
            }

            int backwardStart = Math.Max(0, absoluteMarker - BackwardScanWindowBytes);
            string? foundBackward = ScanRangeForUnityBundleVersion(data, backwardStart, absoluteMarker);
            if (foundBackward is not null)
            {
                return foundBackward;
            }

            searchStart = absoluteMarker + marker.Length;
        }

        return null;
    }

    private static int FindMarker(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, bool asciiCaseInsensitive)
    {
        if (!asciiCaseInsensitive)
        {
            return haystack.IndexOf(needle);
        }

        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                byte a = ToLowerAscii(haystack[i + j]);
                byte b = ToLowerAscii(needle[j]);
                if (a != b)
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    private static byte ToLowerAscii(byte value)
    {
        return value is >= (byte)'A' and <= (byte)'Z'
            ? (byte)(value + ('a' - 'A'))
            : value;
    }

    private static string? ScanRangeForUnityBundleVersion(ReadOnlySpan<byte> data, int startOffset, int endOffset)
    {
        int clampedStart = Math.Max(0, startOffset);
        int clampedEnd = Math.Min(data.Length, endOffset);

        for (int offset = clampedStart; offset <= clampedEnd - 4; offset++)
        {
            if (TryReadUnityLengthPrefixedVersionAt(data, offset, out string? version))
            {
                return version;
            }
        }

        return null;
    }

    private static bool TryReadUnityLengthPrefixedVersionAt(ReadOnlySpan<byte> data, int offset, out string? version)
    {
        version = null;
        if (offset < 0 || offset + 4 > data.Length)
        {
            return false;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        if (length < 3 || length > MaxCandidateVersionBytes || offset + 4 + length > data.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> strBytes = data.Slice(offset + 4, length);
        int dotCount = 0;
        for (int i = 0; i < strBytes.Length; i++)
        {
            byte b = strBytes[i];
            if (b == (byte)'.')
            {
                dotCount++;
            }
            else if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        if (dotCount is < 1 or > 3)
        {
            return false;
        }

        string candidate = Encoding.ASCII.GetString(strBytes);
        if (!PgrVersionComparer.TryParseSegments(candidate, out int major, out _, out _, out _))
        {
            return false;
        }

        if (major >= MinEngineMajorThreshold)
        {
            return false;
        }

        version = candidate;
        return true;
    }

    private static bool TryValidateNumericVersionToken(string? raw, out string? validated)
    {
        validated = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed[0] is 'v' or 'V')
        {
            return false;
        }

        if (!PgrVersionComparer.TryParseSegments(trimmed, out _, out _, out _, out _))
        {
            return false;
        }

        validated = trimmed;
        return true;
    }
}
