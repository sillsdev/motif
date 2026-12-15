using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Parser;
using Xunit;
using SIL.Motif.Tests.TestFixtures;
using System.Runtime.Versioning;

namespace SIL.Motif.Tests.Parser;

public sealed class PanGlossExecutableTests : IDisposable
{
    private static readonly string ParserFileName = HostPlatform.IsWindows ? "pangloss.exe" : "pangloss";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "motif-parser-discovery-" + Guid.NewGuid().ToString("N"));

    public PanGlossExecutableTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AMissingParserIsReportedWithTheFix()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;

        var message = PanGlossExecutable.UnavailableMessage(
            located: null, configuredPath: null, applicationDirectory, ParserFileName, repositoryRoot: null);

        Assert.Contains(Path.Combine(applicationDirectory, ParserFileName) + " (missing)", message, StringComparison.Ordinal);
        Assert.Contains(PanGlossExecutable.PathVariable, message, StringComparison.Ordinal);
        Assert.Contains("beside motif", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACheckoutProbeNamesNoMoreThanFivePathsAndKeepsTheOneBesideMotif()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        for (var version = 0; version < 8; version++) Touch(ReleaseCopyPath(repositoryRoot, "v0.5." + version));

        var message = PanGlossExecutable.UnavailableMessage(
            located: null, configuredPath: null, applicationDirectory, ParserFileName, repositoryRoot);

        Assert.Equal(5, message.Split(" (", StringSplitOptions.None).Length - 1);
        Assert.Contains(Path.Combine(applicationDirectory, ParserFileName) + " (", message, StringComparison.Ordinal);
    }

    [UnsupportedOSPlatform("windows")]
    [RequiresNonWindowsFact]
    public void AFileWithoutExecutePermissionIsReportedAsNotExecutable()
    {
        var file = Touch(Path.Combine(_root, "plain-" + ParserFileName));
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var message = PanGlossExecutable.UnavailableMessage(
            located: file, configuredPath: null, _root, ParserFileName, repositoryRoot: null);

        Assert.Contains(Path.GetFullPath(file) + " (not executable)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AWindowsExecutableBuiltForAnotherCpuIsReportedAsWrongArchitecture()
    {
        var file = Path.Combine(_root, "foreign-pe-" + ParserFileName);
        var image = new byte[256];
        image[0] = (byte)'M'; image[1] = (byte)'Z';
        image[60] = 128;
        image[128] = (byte)'P'; image[129] = (byte)'E';
        // 0x01C4 is IMAGE_FILE_MACHINE_ARMNT, which neither an x64 nor an arm64 host runs.
        image[132] = 0xC4; image[133] = 0x01;
        File.WriteAllBytes(file, image);
        if (!HostPlatform.IsWindows)
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Assert.Equal("wrong architecture", SIL.Motif.Host.PanGloss.ParserIdentity.RejectionOf(file));
    }

    [UnsupportedOSPlatform("windows")]
    [RequiresLinuxFact]
    public void AnExecutableBuiltForAnotherCpuIsReportedAsWrongArchitecture()
    {
        var file = Path.Combine(_root, "foreign-" + ParserFileName);
        var header = new byte[64];
        header[0] = 0x7f; header[1] = (byte)'E'; header[2] = (byte)'L'; header[3] = (byte)'F'; header[4] = 2; header[5] = 1; header[6] = 1;
        header[16] = 2;
        // 40 is EM_ARM, which no x64 or arm64 host runs.
        header[18] = 40;
        header[24] = 1;
        File.WriteAllBytes(file, header);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var message = PanGlossExecutable.UnavailableMessage(
            located: file, configuredPath: null, _root, ParserFileName, repositoryRoot: null);

        Assert.Contains(Path.GetFullPath(file) + " (wrong architecture)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void InsideACheckoutTheSiblingBuildBeatsABundledParser()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        Touch(Path.Combine(applicationDirectory, ParserFileName));
        var beside = Touch(DevelopmentParserPath(repositoryRoot));

        var result = PanGlossExecutable.TryLocate(
            configuredPath: null,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: repositoryRoot);

        // Local work runs the parser being built beside Motif, never a pinned copy left in the output folder.
        Assert.Equal(Path.GetFullPath(beside), result);
    }

    [Fact]
    public void TheNewestSiblingBuildWinsBetweenAReleaseCopyAndTheCargoTarget()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var cargo = Touch(DevelopmentParserPath(repositoryRoot));
        var older = Touch(ReleaseCopyPath(repositoryRoot, "v0.5.0"));
        var newest = Touch(ReleaseCopyPath(repositoryRoot, "v0.5.1"));
        File.SetLastWriteTimeUtc(cargo, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-1));

        var result = PanGlossExecutable.TryLocate(
            configuredPath: null,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: repositoryRoot);

        // PanGloss's managed release build copies its binary to dist/v<version>; the last one built is the one wanted.
        Assert.Equal(Path.GetFullPath(newest), result);
    }

    [Fact]
    public void InsideACheckoutWithNoSiblingBuildTheBundledParserIsUsed()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var bundled = Touch(Path.Combine(applicationDirectory, ParserFileName));

        var result = PanGlossExecutable.TryLocate(
            configuredPath: null,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: repositoryRoot);

        Assert.Equal(Path.GetFullPath(bundled), result);
    }

    [Fact]
    public void ExplicitOverrideIsPreferredToBundledParser()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        Touch(Path.Combine(applicationDirectory, ParserFileName));
        var overridePath = Touch(Path.Combine(_root, "developer", ParserFileName));

        var result = PanGlossExecutable.TryLocate(
            configuredPath: overridePath,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: repositoryRoot);

        Assert.Equal(Path.GetFullPath(overridePath), result);
    }

    [Fact]
    public void MissingExplicitOverrideDoesNotFallThroughToAnotherParser()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        Touch(Path.Combine(applicationDirectory, ParserFileName));
        Touch(DevelopmentParserPath(repositoryRoot));
        var missingOverride = Path.Combine(_root, "missing", ParserFileName);

        var result = PanGlossExecutable.TryLocate(
            configuredPath: missingOverride,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: repositoryRoot);

        Assert.Null(result);
    }

    [Fact]
    public void TheSiblingBuildIsUsedWhenTheBundleIsAbsent()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var repositoryRoot = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var fallback = Touch(DevelopmentParserPath(repositoryRoot));

        var result = PanGlossExecutable.TryLocate(
            configuredPath: null,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: repositoryRoot);

        Assert.Equal(Path.GetFullPath(fallback), result);
    }

    [Fact]
    public void AppRelativeParserIsUsedWithoutRepositoryRoot()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var bundled = Touch(Path.Combine(applicationDirectory, ParserFileName));

        var result = PanGlossExecutable.TryLocate(
            configuredPath: null,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: null);

        Assert.Equal(Path.GetFullPath(bundled), result);
    }

    [Fact]
    public void ReturnsNullWhenNoParserCandidateExists()
    {
        var applicationDirectory = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;

        var result = PanGlossExecutable.TryLocate(
            configuredPath: null,
            applicationDirectory: applicationDirectory,
            fileName: ParserFileName,
            repositoryRoot: null);

        Assert.Null(result);
    }

    private static string DevelopmentParserPath(string repositoryRoot) => Path.GetFullPath(Path.Combine(
        repositoryRoot, "..", "PanGloss", "rust", "target", "release", ParserFileName));

    private static string ReleaseCopyPath(string repositoryRoot, string version) => Path.GetFullPath(Path.Combine(
        repositoryRoot, "..", "PanGloss", "dist", version, ParserFileName));

    private static string Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "parser placeholder");
        return path;
    }
}
