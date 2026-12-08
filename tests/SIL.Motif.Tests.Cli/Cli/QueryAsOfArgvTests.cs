using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class QueryAsOfArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-query-asof-argv-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<CliProcessResult> Run(params string[] options)
    {
        Directory.CreateDirectory(_root);
        return await CliProcess.RunAsync(_root, null, false, ["query", "forms", "--project", GroupCorpusFixture.Create(pristine), .. options]);
    }

    [Fact]
    public async Task AtBaselineIsRefusedWithItsCodeWhenTheProjectHasNoBaseline()
    {
        var result = await Run("--at", "baseline", "--sort", "form:desc", "--json");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("query.state-unavailable", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileStateNeedsNoProjectButAMissingFileIsRefusedWithItsCode()
    {
        Directory.CreateDirectory(_root);
        var missing = Path.Combine(_root, "absent.fwdata");
        var result = await CliProcess.RunAsync(_root, null, false, ["query", "forms", "--at", "file:" + missing, "--json"]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("query.state-unavailable", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileStateMixedWithAStoredStateStillNeedsTheProject()
    {
        Directory.CreateDirectory(_root);
        var result = await CliProcess.RunAsync(_root, null, false, ["query", "forms", "--at", "file:" + Path.Combine(_root, "a.fwdata"), "--vs", "baseline", "--json"]);
        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("query.state-unavailable", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VsAndSortWithoutAtAreRefusedAsInvalid()
    {
        var result = await Run("--vs", "baseline", "--json");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("query.invalid", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("final")]
    public async Task AtAMorphPositionIsRefusedNamingTheNewMeaning(string position)
    {
        var result = await Run("--at", position, "--json");
        var text = result.Output + result.Error;
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("query.state-invalid", text, StringComparison.Ordinal);
        Assert.Contains("morph position", text, StringComparison.Ordinal);
        Assert.Contains("baseline", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--as-of", "baseline")]
    [InlineData("--sides", "both")]
    [InlineData("--trial", "J1")]
    [InlineData("--change", "d>r")]
    public async Task ARemovedFlagIsRefusedNamingWhatItBecame(string flag, string value)
    {
        var result = await Run(flag, value, "--json");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("cli.unknown-flag", result.Output + result.Error, StringComparison.Ordinal);
        Assert.Contains(flag + " is ", result.Output + result.Error, StringComparison.Ordinal);
    }
}
