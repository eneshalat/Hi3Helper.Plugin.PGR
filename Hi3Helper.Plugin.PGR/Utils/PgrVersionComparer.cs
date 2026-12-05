using System;
using System.Globalization;
using Hi3Helper.Plugin.Core.Management;

namespace Hi3Helper.Plugin.PGR.Utils;

internal static class PgrVersionComparer
{
    public static bool TryParseSegments(
        ReadOnlySpan<char> version,
        out int major,
        out int minor,
        out int build,
        out int revision)
    {
        major = 0;
        minor = 0;
        build = 0;
        revision = 0;

        version = version.Trim();
        if (version.IsEmpty)
        {
            return false;
        }

        if (version[0] is 'v' or 'V')
        {
            version = version[1..];
            if (version.IsEmpty)
            {
                return false;
            }
        }

        for (int index = 0; index < 4; index++)
        {
            int dotIndex = version.IndexOf('.');
            ReadOnlySpan<char> segment = dotIndex < 0 ? version : version[..dotIndex];
            if (segment.IsEmpty || !int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                major = 0;
                minor = 0;
                build = 0;
                revision = 0;
                return false;
            }

            switch (index)
            {
                case 0:
                    major = value;
                    break;
                case 1:
                    minor = value;
                    break;
                case 2:
                    build = value;
                    break;
                case 3:
                    revision = value;
                    break;
            }

            if (dotIndex < 0)
            {
                return true;
            }

            version = version[(dotIndex + 1)..];
            if (version.IsEmpty)
            {
                major = 0;
                minor = 0;
                build = 0;
                revision = 0;
                return false;
            }
        }

        major = 0;
        minor = 0;
        build = 0;
        revision = 0;
        return false;
    }

    public static bool TryParseGameVersion(ReadOnlySpan<char> version, out GameVersion result)
    {
        if (TryParseSegments(version, out int major, out int minor, out int build, out int revision))
        {
            result = new GameVersion(major, minor, build, revision);
            return true;
        }

        result = GameVersion.Empty;
        return false;
    }

    public static int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (!TryParseGameVersion(left, out GameVersion leftVersion))
        {
            throw new FormatException($"Invalid version string: '{left}'.");
        }

        if (!TryParseGameVersion(right, out GameVersion rightVersion))
        {
            throw new FormatException($"Invalid version string: '{right}'.");
        }

        return Compare(leftVersion, rightVersion);
    }

    public static int Compare(GameVersion left, GameVersion right)
    {
        int cmp = left.Major.CompareTo(right.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = left.Minor.CompareTo(right.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = left.Build.CompareTo(right.Build);
        if (cmp != 0)
        {
            return cmp;
        }

        return left.Revision.CompareTo(right.Revision);
    }

    public static bool AreEqual(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        return TryParseGameVersion(left, out GameVersion leftVersion)
            && TryParseGameVersion(right, out GameVersion rightVersion)
            && Compare(leftVersion, rightVersion) == 0;
    }

    public static string ToNormalizedString(GameVersion version)
    {
        return version.Revision == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{version.Build}")
            : string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}");
    }
}
