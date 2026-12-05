using System;
using System.IO;
using System.Text;

namespace Hi3Helper.Plugin.PGR.Utils;

internal static class SafePathValidator
{
    public static string ResolveSafePath(string rootDirectory, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (rootDirectory.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Root directory contains a NUL byte.", nameof(rootDirectory));
        }

        if (!TryNormalizeRelativeKey(relativePath, out string normalizedKey))
        {
            throw new InvalidDataException($"Invalid or unsafe relative path: '{relativePath}'.");
        }

        if (!TryResolveNormalizedPath(rootDirectory, normalizedKey, out string fullPath))
        {
            throw new InvalidDataException($"Relative path escapes root directory: '{relativePath}'.");
        }

        return fullPath;
    }

    public static bool TryResolveSafePath(string rootDirectory, string relativePath, out string fullPath)
    {
        fullPath = string.Empty;

        if (string.IsNullOrWhiteSpace(rootDirectory) || rootDirectory.IndexOf('\0') >= 0)
        {
            return false;
        }

        if (!TryNormalizeRelativeKey(relativePath, out string normalizedKey))
        {
            return false;
        }

        return TryResolveNormalizedPath(rootDirectory, normalizedKey, out fullPath);
    }

    public static string NormalizeRelativeKey(string relativePath)
    {
        if (!TryNormalizeRelativeKey(relativePath, out string normalizedKey))
        {
            throw new InvalidDataException($"Invalid or unsafe relative path: '{relativePath}'.");
        }

        return normalizedKey;
    }

    private static bool TryResolveNormalizedPath(string rootDirectory, string normalizedKey, out string fullPath)
    {
        fullPath = string.Empty;

        try
        {
            string fullRoot = Path.GetFullPath(rootDirectory);
            string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) || fullRoot.EndsWith(Path.AltDirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;

            string nativeRelative = normalizedKey.Replace('/', Path.DirectorySeparatorChar);
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, nativeRelative));

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (candidate.Length <= rootWithSep.Length || !candidate.StartsWith(rootWithSep, comparison))
            {
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryNormalizeRelativeKey(string? relativePath, out string normalizedKey)
    {
        normalizedKey = string.Empty;

        if (string.IsNullOrEmpty(relativePath) || relativePath.IndexOf('\0') >= 0)
        {
            return false;
        }

        string trimmed = relativePath.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed[0] is '/' or '\\' || trimmed.IndexOf(':') >= 0)
        {
            return false;
        }

        if (Path.IsPathRooted(trimmed) || Path.IsPathFullyQualified(trimmed))
        {
            return false;
        }

        string[] rawSegments = trimmed.Split(['/', '\\']);
        var sb = new StringBuilder(trimmed.Length);
        char[] invalidNameChars = Path.GetInvalidFileNameChars();

        foreach (string segment in rawSegments)
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == ".." || segment.IndexOfAny(invalidNameChars) >= 0)
            {
                return false;
            }

            if (sb.Length > 0)
            {
                sb.Append('/');
            }

            sb.Append(segment);
        }

        if (sb.Length == 0)
        {
            return false;
        }

        normalizedKey = sb.ToString();
        return true;
    }
}
