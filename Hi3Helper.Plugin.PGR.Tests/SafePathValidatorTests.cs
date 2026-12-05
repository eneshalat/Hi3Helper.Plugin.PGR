using System;
using System.IO;
using Hi3Helper.Plugin.PGR.Utils;
using Xunit;

namespace Hi3Helper.Plugin.PGR.Tests;

public sealed class SafePathValidatorTests : IDisposable
{
    private readonly string _tempRoot;

    public SafePathValidatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pgr-path-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("PGR.exe", "PGR.exe")]
    [InlineData("PGR_Data/globalgamemanagers", "PGR_Data/globalgamemanagers")]
    [InlineData("PGR_Data\\StreamingAssets\\bundles\\file.ab", "PGR_Data/StreamingAssets/bundles/file.ab")]
    [InlineData("./PGR_Data/data.unity3d", "PGR_Data/data.unity3d")]
    [InlineData(".\\PGR_Data\\Managed\\Assembly-CSharp.dll", "PGR_Data/Managed/Assembly-CSharp.dll")]
    [InlineData("  ././sub/dir..name/..hidden  ", "sub/dir..name/..hidden")]
    public void ValidRelativePaths_ResolveAndNormalize(string relativePath, string expectedNormalized)
    {
        string normalized = SafePathValidator.NormalizeRelativeKey(relativePath);
        Assert.Equal(expectedNormalized, normalized);

        string resolved = SafePathValidator.ResolveSafePath(_tempRoot, relativePath);
        string expectedFull = Path.GetFullPath(Path.Combine(_tempRoot, expectedNormalized.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(expectedFull, resolved);

        Assert.True(SafePathValidator.TryResolveSafePath(_tempRoot, relativePath, out string tryResolved));
        Assert.Equal(expectedFull, tryResolved);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("./")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/../../b")]
    [InlineData("a\\..\\..\\b")]
    [InlineData("a/../b")]
    [InlineData("a/b/..")]
    [InlineData("a\\b\\..")]
    [InlineData("/etc/passwd")]
    [InlineData("\\Windows\\System32")]
    [InlineData("C:\\evil.dll")]
    [InlineData("C:/evil.dll")]
    [InlineData("C:evil.dll")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("//server/share/x")]
    [InlineData("\\\\?\\C:\\evil.dll")]
    [InlineData("foo\0bar")]
    [InlineData("PGR.exe\0.txt")]
    [InlineData("sub/file.txt:ads")]
    public void AdversarialPaths_AreRejected(string adversarialPath)
    {
        Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafePath(_tempRoot, adversarialPath));
        Assert.Throws<InvalidDataException>(() => SafePathValidator.NormalizeRelativeKey(adversarialPath));
        Assert.False(SafePathValidator.TryResolveSafePath(_tempRoot, adversarialPath, out string resolved));
        Assert.Equal(string.Empty, resolved);
    }

    [Fact]
    public void RootPrefixBoundary_CaseInsensitiveSiblingDirectory_IsRejected()
    {
        string gameRoot = Path.Combine(_tempRoot, "Game");
        string siblingEvilRoot = Path.Combine(_tempRoot, "GameEvil");
        Directory.CreateDirectory(gameRoot);
        Directory.CreateDirectory(siblingEvilRoot);

        Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafePath(gameRoot, "../GameEvil/evil.dll"));
        Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafePath(gameRoot, "..\\gameevil\\evil.dll"));
        Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafePath(@"C:\Game", @"..\GameEvil\evil.dll"));
        Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafePath(@"C:\Game", @"C:\GameEvil\evil.dll"));
    }

    [Fact]
    public void InvalidRootDirectory_IsRejected()
    {
        Assert.False(SafePathValidator.TryResolveSafePath("", "PGR.exe", out string resolvedEmpty));
        Assert.Equal(string.Empty, resolvedEmpty);

        Assert.False(SafePathValidator.TryResolveSafePath("   ", "PGR.exe", out string resolvedWhitespace));
        Assert.Equal(string.Empty, resolvedWhitespace);

        Assert.ThrowsAny<ArgumentException>(() => SafePathValidator.ResolveSafePath("", "PGR.exe"));
    }
}
