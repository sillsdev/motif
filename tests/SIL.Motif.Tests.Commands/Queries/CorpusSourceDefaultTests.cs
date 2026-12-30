using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A project's corpus and word-list Sources are the corpus of every verb that takes <c>--corpus</c> when the flag is left out.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class CorpusSourceDefaultTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.Tests.CorpusDefault", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Listed(params string[] forms) => "form\tcount\n" + string.Concat(forms.Select((form, at) => form + "\t" + (at + 1) + "\n"));

    private string Project(params SeededSourceList.Item[] sources)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, sources);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
        Directory.CreateDirectory(corpora);
        File.WriteAllText(Path.Combine(corpora, "words.tsv"), Listed("kaon", "kaonan", "bahaan"));
        File.WriteAllText(Path.Combine(corpora, "other.tsv"), Listed("zzz"));
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        return path;
    }

    private static SeededSourceList.Item Words(string id, string kind = "word-list", string path = "words.tsv", string? status = null) =>
        new(id, id, "", kind, null, status, path);

    [Fact]
    public void FormsWithoutTheFlagReadsTheSourcesAndSaysSo()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \"kaon.*\"", ProjectPath: Project(Words("W1"))), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, outcome.Value!.Matched);
        Assert.EndsWith("words.tsv", outcome.Value.Corpus.Source);
        Assert.Equal("Sources: W1", outcome.Value.Corpus.Origin);
    }

    [Fact]
    public void ASourceNamedAfterSourceColonIsTheOnlyOneRead()
    {
        var project = Project(Words("W1"), Words("W2", "corpus", "other.tsv"));

        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest("source:w2", "form ~ \".*\"", ProjectPath: project), TestActors.Person);

        Assert.Equal(1, outcome.Value!.Matched);
        Assert.Equal("Sources: W2", outcome.Value.Corpus.Origin);
    }

    [Fact]
    public void NonWordAndRemovedSourcesAreNotRead()
    {
        var project = Project(Words("W1"), Words("N1", "non-word", "other.tsv"), Words("R1", "corpus", "other.tsv", "Removed"));

        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: project), TestActors.Person);

        Assert.Equal(3, outcome.Value!.Matched);
        Assert.Equal("Sources: W1", outcome.Value.Corpus.Origin);
    }

    [Fact]
    public void TheAffectedUniverseReadsNonWordSourcesToo_AndNamesEachSource()
    {
        var project = Project(Words("W1"), Words("N1", "non-word", "other.tsv"), Words("R1", "corpus", "other.tsv", "Removed"));

        var outcome = ProjectSources.ResolveUniverse(project);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["W1", "N1"], outcome.Value!.Sources);
        Assert.Equal(["W1", "N1"], outcome.Value.Parts!.Select(part => part.Id));
        Assert.Equal(SIL.Motif.Scripture.SourceKind.NonWord, outcome.Value.Parts![1].Kind);
        Assert.True(ProjectSources.Declares(project, null, universe: true));
    }

    [Fact]
    public void AProjectWithOnlyANonWordSourceDeclaresNoCorpusButItDeclaresAUniverse()
    {
        var project = Project(Words("N1", "non-word", "other.tsv"));

        Assert.False(ProjectSources.Declares(project));
        Assert.True(ProjectSources.Declares(project, null, universe: true));
    }

    [Theory]
    [InlineData("corpus")]
    [InlineData("word-list")]
    public void AQueryOfAProjectWhoseOnlySourceLacksAPathRefusesInsteadOfReadingTexts(string kind)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(Project(Words("W1", kind, "")), "words", Pair: "suffix"), TestActors.Person);

        Assert.Equal(RefusalCodes.SourcePathMissing, outcome.Refusal?.Code);
        Assert.Contains("compose-set-source-path", outcome.Refusal!.Message);
    }

    [Fact]
    public void ATrialOfAProjectWhoseOnlySourceLacksAPathNamesTheStepThatGivesItOne()
    {
        var project = Project(Words("W1", path: ""));

        var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(project, "1.0", "proposal/x"), null, null, CancellationToken.None);

        Assert.Equal(RefusalCodes.SourcePathMissing, frozen.Refusal?.Code);
        Assert.Contains("compose-set-source-path", frozen.Refusal!.Message);
    }

    [Fact]
    public void FormsWithAPathUsesThePathAndSaysNothingOfTheSources()
    {
        var project = Project(Words("W1"));
        var other = Path.Combine(Path.GetDirectoryName(project)!, "corpora", "other.tsv");

        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(other, "form ~ \".*\"", ProjectPath: project), TestActors.Person);

        Assert.Equal(1, outcome.Value!.Matched);
        Assert.Null(outcome.Value.Corpus.Origin);
    }

    [Fact]
    public void PairsWithoutTheFlagReadsTheSources()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(Project(Words("W1")), "words", Pair: "suffix"), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("Sources: W1", (string?)outcome.Value!["corpus"]!["origin"]);
    }

    [Fact]
    public void WithNoSourceTheRefusalIsCorpusNoSourceAndNamesSourceAdd()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: Project()), TestActors.Person);

        Assert.Equal("corpus.no-source", outcome.Refusal!.Code);
        Assert.Contains("source add", outcome.Refusal.Message);
    }

    [Fact]
    public void AnUnknownSourceIsRefusedAsNotFound()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest("source:nope", "form ~ \".*\"", ProjectPath: Project(Words("W1"))), TestActors.Person);

        Assert.Equal("source.not-found", outcome.Refusal!.Code);
    }

    [Fact]
    public void ASourcePathThatIsMissingIsRefusedByName()
    {
        var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(null, "form ~ \".*\"", ProjectPath: Project(Words("W1", path: "gone.tsv"))), TestActors.Person);

        Assert.Contains("gone.tsv", outcome.Refusal!.Message);
        Assert.Contains("does not exist", outcome.Refusal.Message);
    }

    [Fact]
    public void WithNoProjectOrSourceThePairsRefusalNamesTheInFlag()
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "words", Pair: "suffix"), TestActors.Person);

        Assert.Contains("--in corpus:<paths>", outcome.Refusal!.Message);
    }
}
