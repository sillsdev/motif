using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>
/// A Trial of the default Selection freezes the Texts and words it measures when it is queued: both sides measure
/// that set, an excluded Text's words are on neither side, and a later change to the default moves neither (#1332).
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialExcludedTextsTests : IDisposable
{
    private const string ExtraForm = "mobilesandy";
    private static readonly SelectionParsingLimits Limits = new(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null);
    private readonly WalkthroughProject _project;
    private readonly string _parser;
    private readonly Guid _extraText;

    public TrialExcludedTextsTests(PristineProjectFixture pristine)
    {
        var extra = Guid.Empty;
        _project = new WalkthroughProject(pristine,
            configure: (cache, _, _) => extra = SeededProject.SeedExtraText(cache, "Extra Text", ExtraForm));
        _extraText = extra;
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
    }

    public void Dispose() => _project.Dispose();

    private string QueueTrial(out List<string> beforeWords, out string proposalId,
        Func<EnqueueTrialRequest, EnqueueTrialRequest>? shape = null)
    {
        var created = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "excluded-texts", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        proposalId = created.Value!.ProposalId;
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", proposalId);
        if (shape is not null) request = shape(request);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        var ids = new List<string>();
        var queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, _, onPartial, earlier, _) =>
        {
            var assess = TrialBaselines.Assess(_project.FwDataPath, words, _project.ManagedRoot, _parser,
                CancellationToken.None, limits, writingSystemId: null, onPartial: onPartial, alsoProtect: earlier);
            if (assess.Succeeded) ids.AddRange(assess.Value!.AssessmentIds);
            return assess;
        });
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var repository = new AssessmentRepository(database);
        beforeWords = [.. ids.SelectMany(id => repository.Get(id).Selection.Words).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return queued.Value!.JobId;
    }

    [Fact]
    public void BothSidesMeasureTheFrozenWordsAndTheExcludedTextsWordIsOnNeither()
    {
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [_extraText] });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var jobId = QueueTrial(out var beforeWords, out _);

        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(jobId)!.InputJson);
        Assert.True(input.DefaultSelection is not null,
            $"words={input.Words?.Count}; wordList={input.WordList is not null}; review={input.ReviewInputs is not null}");
        var frozen = Assert.IsType<FrozenDefaultSelection>(input.DefaultSelection);
        Assert.Equal([_extraText], frozen.ExcludedTextIds);
        Assert.Equal([_project.TextId], frozen.TextIds);
        var afterWords = (input.Words ?? JobWordLists.Read(database, input.WordList!)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(beforeWords, afterWords);
        Assert.Contains(SeededProject.AnalysedWordForm, afterWords);
        Assert.DoesNotContain(ExtraForm, afterWords);
        Assert.DoesNotContain(ExtraForm, beforeWords);
    }

    [Fact]
    public void ChangingTheDefaultAfterQueueingMovesNeitherTheWordsNorThePopulation()
    {
        var first = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [_extraText] });
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var jobId = QueueTrial(out _, out var proposalId);
        var project = new ProjectLocator(Path.GetFullPath(_project.FwDataPath),
            Path.GetFileNameWithoutExtension(_project.FwDataPath));

        var cleared = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default", [_project.TextId, _extraText], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), first.Value!.Selection!.Revision) { ExcludedTextIds = [] });
        Assert.True(cleared.Succeeded, cleared.Refusal?.Message);

        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var trial = Trials.LatestFor(database, project, proposalId)!;
        Assert.Equal(jobId, trial.JobId);
        Assert.Equal(TrialWordScope.DefaultSelection, trial.WordScope);
        Assert.Contains(_extraText.ToString("D"), trial.Population!.Source, StringComparison.Ordinal);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(jobId)!.InputJson);
        var words = input.Words ?? JobWordLists.Read(database, input.WordList!);
        Assert.DoesNotContain(ExtraForm, words);
    }

    [Fact]
    public void ADeclaredWordThatOccursOnlyInAnExcludedTextIsStillMeasured()
    {
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [_extraText] });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);

        var jobId = QueueTrial(out _, out _, request => request with { ExpectedLosses = [ExtraForm] });

        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(jobId)!.InputJson);
        Assert.NotNull(input.DefaultSelection);
        var words = (input.Words ?? JobWordLists.Read(database, input.WordList!)).ToArray();
        Assert.Contains(SeededProject.AnalysedWordForm, words);
        Assert.Contains(ExtraForm, words);
        Assert.Equal(words.Length, words.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void WithoutCurrentEvidenceATrialOfADefaultThatExcludesTextsIsRefusedInsteadOfMeasuringThem()
    {
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default", [], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null) { ExcludedTextIds = [_extraText] });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var created = ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, "1.0", "excluded-no-evidence", null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var request = new EnqueueTrialRequest(_project.FwDataPath, "1.0", created.Value!.ProposalId);
        Assert.True(TrialBaselines.EnsureCurrentBaseline(request, _project.ManagedRoot).Succeeded);
        using (var database = ProjectMotifDatabase.Open(_project.FwDataPath))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            // An Apply after the Baseline leaves no current evidence.
            command.CommandText = """
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ('receipt/late', $id, 'sha256:b', '{}', '2999-01-01T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$id", created.Value.ProposalId);
            command.ExecuteNonQuery();
        }

        var queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, _, _, _, _) =>
            TrialBaselines.Assess(_project.FwDataPath, words, _project.ManagedRoot, _parser, CancellationToken.None, limits));

        Assert.False(queued.Succeeded);
        Assert.Equal("selection.excluded-unresolved", queued.Refusal!.Code);
        Assert.Contains("baseline capture", queued.Refusal.Message, StringComparison.Ordinal);
    }
}
