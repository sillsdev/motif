using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class AnalysesWordArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-analyses-word-argv-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private async Task<AnalysisAggregateProjection> Read(string path, params string[] more)
    {
        var result = await CliProcess.RunAsync(_root, null, false, ["analyses", "--project", path, .. more, "--json"]);
        Assert.True(result.ExitCode == 0, result.Error);
        return ProjectionJson.Deserialize<AnalysisAggregateProjection>(result.Output)!;
    }

    [Fact]
    public async Task EachWordReturnsOnlyItsOwnManualAnalysesAndAnUnknownWordReturnsNone()
    {
        Directory.CreateDirectory(_root);
        var path = TwoManualAnalysesProject.Create(pristine);

        var all = await Read(path);
        var first = await Read(path, "--word", SeededProject.AnalysedWordForm);
        var other = await Read(path, "--word", TwoManualAnalysesProject.OtherWordForm);
        var unknown = await Read(path, "--word", "absent-exact-form");

        Assert.Equal([SeededProject.AnalysedWordForm, TwoManualAnalysesProject.OtherWordForm], all.WordForms.Select(form => form.Form).Order());
        var firstForm = Assert.Single(first.WordForms);
        Assert.Equal(SeededProject.AnalysedWordForm, firstForm.Form);
        var otherForm = Assert.Single(other.WordForms);
        Assert.Equal(TwoManualAnalysesProject.OtherWordForm, otherForm.Form);
        Assert.NotEqual(firstForm.ManualAnalyses[0].ContentDigest, otherForm.ManualAnalyses[0].ContentDigest);
        Assert.Empty(unknown.WordForms);
        Assert.Equal(0, unknown.WordFormCount);
    }

    [Theory]
    [InlineData("positional")]
    [InlineData("blank")]
    [InlineData("valueless")]
    public async Task AWordTheVerbCannotUseIsUsageNotAnUnfilteredList(string shape)
    {
        Directory.CreateDirectory(_root);
        var path = pristine.CopyProjectFile();
        string[] extra = shape switch
        {
            "positional" => [SeededProject.AnalysedWordForm],
            "blank" => ["--word", " "],
            _ => ["--word"],
        };
        var result = await CliProcess.RunAsync(_root, null, false, ["analyses", "--project", path, .. extra, "--json"]);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
    }
}
