using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class IssueSizeCliTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-issue-size-cli-");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void ASizeIsGivenShownAndListed()
    {
        Directory.CreateDirectory(_root);
        var project = pristine.CopyProjectFile();
        string Run(int exit, params string[] args)
        {
            var run = CliInProcess.Run(_root, null, true, [.. args, "--project", project]);
            Assert.True(exit == run.ExitCode, run.Output + run.Error);
            return run.Output + run.Error;
        }

        Run(0, "project", "initialize", "--confirm",
            "Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?");
        Assert.Contains("Size: 12 running word(s), given by hand", Run(0, "issue", "add", "--title", "One", "--size", "12"), StringComparison.Ordinal);
        Run(0, "issue", "add", "--title", "Two");
        var listed = Run(0, "issue", "list", "--open");
        Assert.Contains("One  size 12 (hand)", listed, StringComparison.Ordinal);
        Assert.Contains("Two  size none", listed, StringComparison.Ordinal);
        Assert.Contains("Size: none", Run(0, "issue", "show", "BI-2"), StringComparison.Ordinal);
        Assert.Equal(40, JsonAssert.Parse(Run(0, "issue", "edit", "BI-2", "--size", "40", "--json"))["item"]!["size"]!.GetValue<int>());
        var cleared = JsonAssert.Parse(Run(0, "issue", "edit", "BI-2", "--clear-size", "--json"))["item"]!;
        Assert.Null(cleared["size"]);
        Assert.Contains("Size: none", Run(0, "issue", "show", "BI-2"), StringComparison.Ordinal);
        Run(0, "issue", "add", "--title", "Labelled", "--label", "size:99");
        Assert.Contains("Size: 99 running word(s), from size label", Run(0, "issue", "show", "BI-3"), StringComparison.Ordinal);
        Assert.Contains("Labelled  size 99 (label)", Run(0, "issue", "list", "--open"), StringComparison.Ordinal);
        Assert.Contains("--size takes a whole number", Run(1, "issue", "add", "--title", "Three", "--size", "many"), StringComparison.Ordinal);
        Assert.Contains("no word set and no words", Run(1, "issue", "edit", "--count-size", "BI-1"), StringComparison.Ordinal);
    }
}
