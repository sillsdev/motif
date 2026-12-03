using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.TestInfrastructure;

public sealed class TestTempDirectoryTests
{
    [Fact]
    public void TheProcessTemporaryDirectoryIsTheOneRunRoot()
    {
        Assert.Equal(Path.TrimEndingDirectorySeparator(TestTempDirectory.RunRoot),
            Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Assert.StartsWith(TestTempDirectory.OriginalTempPath, TestTempDirectory.RunRoot, StringComparison.Ordinal);
        Assert.StartsWith("motif-tests-" + Environment.ProcessId + "-", Path.GetFileName(TestTempDirectory.RunRoot), StringComparison.Ordinal);
    }

    [Fact]
    public void DisposeDeletesTheDirectoryWithItsContents()
    {
        string path;
        using (var directory = TestTempDirectory.Create("test-temp-directory-"))
        {
            path = directory.FullName;
            Assert.Equal(TestTempDirectory.RunRoot, Path.GetDirectoryName(path));
            Directory.CreateDirectory(directory.Combine("nested"));
            File.WriteAllText(directory.Combine(Path.Combine("nested", "file.txt")), "x");
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void ADirectoryThatIsNotDisposedIsReportedAsALeak()
    {
        var undisposed = TestTempDirectory.Create("source-approval-");
        try
        {
            Assert.Contains(TestTempDirectory.FindLeaks(), leak => leak.Contains(undisposed.FullName, StringComparison.Ordinal));
        }
        finally { undisposed.Dispose(); }

        Assert.DoesNotContain(TestTempDirectory.FindLeaks(), leak => leak.Contains(undisposed.FullName, StringComparison.Ordinal));
    }

    [Fact]
    public void AGuardedFolderMadeWithoutTheHelperIsReportedAndNothingOutsideTheRunRootIsDeleted()
    {
        var stray = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "motif-baseline-capture-argv-stray")).FullName;
        try
        {
            Assert.Contains(TestTempDirectory.FindLeaks(), leak => leak.Contains(stray, StringComparison.Ordinal));
        }
        finally { Directory.Delete(stray, recursive: true); }
    }
}
