using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A project's <c>[corpus] source</c> is the corpus of every verb that takes <c>--corpus</c> when the flag is left out.</summary>
public sealed class CorpusSourceDefaultTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("corpus-default").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Project(string? toml)
    {
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), Listed("kaon", "kaonan", "bahaan"));
        var project = Path.Combine(_folder, "lane.fwdata");
        File.WriteAllText(project, "marker");
        if (toml is not null) File.WriteAllText(Path.Combine(_folder, "lane.motif.toml"), toml);
        return project;
    }

    private static string Listed(params string[] forms) => "form\tcount\n" + string.Concat(forms.Select((form, at) => form + "\t" + (at + 1) + "\n"));

    private const string Declared = "[corpus]\nsource = \"words.tsv\"\n";

    [Fact]
    public void FormsWithoutTheFlagReadsTheDeclaredCorpusAndSaysSo()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \"kaon.*\"", ProjectPath: Project(Declared)));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, outcome.Value!.Matched);
        Assert.Equal(Path.Combine(_folder, "words.tsv"), outcome.Value.Corpus.Source);
        Assert.Equal("[corpus] source", outcome.Value.Corpus.Origin);
    }

    [Fact]
    public void FormsWithTheFlagUsesTheFlagAndSaysNothingOfTheConfiguration()
    {
        var other = Path.Combine(_folder, "other.tsv");
        File.WriteAllText(other, Listed("zzz"));

        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(other, "form ~ \".*\"", ProjectPath: Project(Declared)));

        Assert.Equal(1, outcome.Value!.Matched);
        Assert.Null(outcome.Value.Corpus.Origin);
    }

    [Fact]
    public void PairsWithoutTheFlagReadsTheDeclaredCorpus()
    {
        var outcome = CorpusQueryCommand.Pairs(new PairsQueryRequest(null, "suffix", ProjectPath: Project(Declared)));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("[corpus] source", outcome.Value!.Corpus.Origin);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[parser]\nwork-limit = \"1000\"\n")]
    public void WithNeitherTheRefusalNamesTheFlagAndTheKey(string? toml)
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: Project(toml)));

        Assert.False(outcome.Succeeded);
        Assert.Contains("--corpus", outcome.Refusal!.Message);
        Assert.Contains("[corpus] source", outcome.Refusal.Message);
    }

    [Fact]
    public void AMissingProjectIsRefusedAsAMissingProjectWhateverTheCorpus()
    {
        var outcome = CorpusQueryCommand.Pairs(new PairsQueryRequest(null, "suffix", ProjectPath: Path.Combine(_folder, "nope.fwdata")));

        Assert.Equal("project.not-found", outcome.Refusal!.Code);
    }

    [Fact]
    public void WithNoProjectEitherTheRefusalNamesTheFlagAndTheKey()
    {
        var outcome = CorpusQueryCommand.Pairs(new PairsQueryRequest(null, "suffix"));

        Assert.Contains("--corpus", outcome.Refusal!.Message);
        Assert.Contains("[corpus] source", outcome.Refusal.Message);
        Assert.Contains("--project", outcome.Refusal.Message);
    }

    [Fact]
    public void ADeclaredPathThatIsMissingIsRefusedByName()
    {
        var project = Project("[corpus]\nsource = \"gone.tsv\"\n");

        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: project));

        Assert.Contains("gone.tsv", outcome.Refusal!.Message);
        Assert.Contains("does not exist", outcome.Refusal.Message);
    }

    [Fact]
    public void TrialSiblingsWithoutTheFileReadTheDeclaredCorpus()
    {
        var request = new EnqueueTrialRequest(Project(Declared), "v", "p") { Words = ["kaon"], Siblings = new TrialSiblingsRequest(null) };

        Assert.Null(TrialSiblingResolver.Check(request));
        var resolved = TrialSiblingResolver.ResolveCorpus(request);

        Assert.True(resolved.Succeeded, resolved.Refusal?.Message);
        Assert.Equal(3, resolved.Value!.Types.Count);
    }

    [Fact]
    public void TrialSiblingsWithNeitherNameTheFlagAndTheKey()
    {
        var request = new EnqueueTrialRequest(Project(null), "v", "p") { Words = ["kaon"], Siblings = new TrialSiblingsRequest(null) };

        var refusal = TrialSiblingResolver.Check(request);

        Assert.Contains("--corpus-types", refusal!.Message);
        Assert.Contains("[corpus] source", refusal.Message);
    }

    [Fact]
    public void ConfigShowReportsADeclaredSourceThatIsMissing()
    {
        var project = Project("[corpus]\nsource = \"gone.tsv\"\n");

        var shown = ConfigCommands.Show(new ShowConfigRequest(project, "1.0"));

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal("gone.tsv", shown.Value!.CorpusSource);
        Assert.Contains("gone.tsv", shown.Value.CorpusSourceProblem);
        Assert.Contains("does not exist", shown.Value.CorpusSourceProblem);
    }

    [Fact]
    public void ConfigShowReportsNoProblemForADeclaredSourceThatExists()
    {
        var shown = ConfigCommands.Show(new ShowConfigRequest(Project(Declared), "1.0"));

        Assert.Null(shown.Value!.CorpusSourceProblem);
    }
}
