using SIL.Motif.Commands;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Host;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Jobs;

/// <summary>A Trial whose change affects no word, with no canary, parses no word on either side; a whole-corpus universe is not that.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialNothingAffectedTests : IDisposable
{
    private readonly IDisposable? _pinned = FakeParser.WhenNonePinned();
    private readonly WalkthroughProject _project;
    private readonly string _parser;
    private readonly IDisposable _screen;
    private Guid _extraText;

    public TrialNothingAffectedTests(PristineProjectFixture pristine)
    {
        _project = new WalkthroughProject(pristine, configure: (cache, _, _) =>
        {
            _extraText = SeededProject.SeedExtraText(cache, "Extra Text", SeededProject.AnalysedWordForm);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.GenreListOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
                var genre = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>()
                    .Create(MotifCorpusGenre.Id, cache.LangProject.GenreListOA);
                cache.ServiceLocator.GetInstance<ITextRepository>().GetObject(_extraText).GenresRC.Add(genre);
            });
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.AnalysedWordForm);
        });
        File.WriteAllText(Path.ChangeExtension(_project.FwDataPath, ".motif.toml"), "[trial]\ncanary = 0\n");
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_project.FwDataPath, "Default",
            [_project.TextId], [], SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
        _screen = AffectedSubject.Source.Set(() => new AllNoSource());
    }

    public void Dispose()
    {
        _screen.Dispose();
        _project.Dispose();
        _pinned?.Dispose();
    }

    private sealed class AllNoSource : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            new([.. input.Words.Select(word => new MarkedWord(word, "no", [], null))], [], null, MarkedScreenSource.Name, 0.1);
    }

    // The other ways a Trial can end up with no before word; each is set on the finished Trial's stored input.
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("unknown", false)]
    [InlineData("unknown", true)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    [InlineData("missing rows", false)]
    [InlineData("missing rows", true)]
    public async Task ApplyAsksForNoBeforeMeasurementOnlyWhenTheSetWasWorkedOutEmpty(string? otherReason, bool agent)
    {
        MakeTheCurrentAssessmentStale();
        var (proposalId, jobId, _) = await Trial(wholeCorpus: false);
        if (otherReason is not null) RewriteAffected(jobId, otherReason);

        // `apply` on a bound Dry Run judges Readiness without first asking how fresh the Trial is.
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(_project.FwDataPath,
            MotifProductVersion.CurrentText, "drop-text"), TestActors.Person);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(_project.FwDataPath, MotifProductVersion.CurrentText,
            proposalId), new InCommandRun(_project.ManagedRoot, null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project.FwDataPath, MotifProductVersion.CurrentText,
            proposalId, agent ? TestActors.Agent : TestActors.Person,
            Attribution: new ApplyAttribution("Drop the extra Text.")));

        // An agent never reaches the before check: without a [gate] it applies nothing, and a [gate] judges instead.
        if (agent)
            Assert.False(applied.Succeeded);
        else if (otherReason is null)
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
        else
            Assert.Contains(otherReason == "missing rows" ? "no saved Baseline parse" : "no before measurement",
                applied.Refusal?.Message ?? "applied");
    }

    [Fact]
    public async Task ATrialWithNoBeforeWordStaysCurrentForApply()
    {
        MakeTheCurrentAssessmentStale();
        var (proposalId, _, _) = await Trial(wholeCorpus: false);

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_project.FwDataPath, proposalId, null,
            TestActors.Person, new ApplyAttribution("Drop the extra Text."),
            NoBackground: true), parserPath: _parser);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Theory]
    [InlineData("parser")]
    [InlineData("another Proposal applied")]
    [InlineData("Proposal")]
    public async Task ATrialWithNoBeforeWordIsStaleAfterAChange(string changed)
    {
        var (proposalId, _, _) = await Trial(wholeCorpus: false);
        var (path, version) = (_project.FwDataPath, MotifProductVersion.CurrentText);
        if (changed == "parser")
            File.AppendAllText(_parser, " ");
        else if (changed == "Proposal")
            ChangeCompounding("drop-text");
        else
        {
            var other = ProposalCommands.New(new NewDraftRequest(path, version, "other", "other"), TestActors.Person);
            Assert.True(other.Succeeded, other.Refusal?.Message);
            ChangeCompounding("other");
            DraftRationale.Author(path, "other", "Allow default compounding", "It is wanted.");
            var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, version, "other"), TestActors.Person);
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(path, version, other.Value!.ProposalId),
                new InCommandRun(_project.ManagedRoot, null), CancellationToken.None);
            Assert.True(dried.Succeeded, dried.Refusal?.Message);
            var forced = ProposalCommands.Apply(new ApplyRequest(path, version, other.Value.ProposalId,
                TestActors.Person, Force: true));
            Assert.True(forced.Succeeded, forced.Refusal?.Message);
        }

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, proposalId, null,
            TestActors.Person, new ApplyAttribution("Drop the extra Text."), NoBackground: true), parserPath: _parser);

        Assert.Equal("apply.trial-stale", applied.Refusal?.Code);
    }

    // Nothing else is changed, so only the set not being worked out empty can make the Trial stale.
    [Theory]
    [InlineData("unknown")]
    [InlineData("failed")]
    [InlineData("missing rows")]
    public async Task ATrialWithNoBeforeRunIsStaleUnlessItsSetWasWorkedOutEmpty(string otherReason)
    {
        var (proposalId, jobId, _) = await Trial(wholeCorpus: false);
        RewriteAffected(jobId, otherReason);

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_project.FwDataPath, proposalId, null,
            TestActors.Person, new ApplyAttribution("Drop the extra Text."), NoBackground: true), parserPath: _parser);

        Assert.Equal("apply.trial-stale", applied.Refusal?.Code);
    }

    [Fact]
    public async Task ABeforePinThatNamesTheParserStaysCurrentWithoutAssessmentIds()
    {
        var (proposalId, jobId, _) = await Trial(wholeCorpus: false);
        // Without a worked-out empty set, only the pin's parser can keep this Trial current.
        RewriteAffected(jobId, "unknown");
        NameTheParserOnTheBeforePin();

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_project.FwDataPath, proposalId, null,
            TestActors.Person, new ApplyAttribution("Drop the extra Text."), NoBackground: true), parserPath: _parser);

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private void NameTheParserOnTheBeforePin()
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        using var connection = database.OpenConnection();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT ReportId, SummaryJson FROM ReviewReports;";
        string reportId;
        JsonNode summary;
        using (var row = select.ExecuteReader())
        {
            Assert.True(row.Read());
            (reportId, summary) = (row.GetString(0), JsonNode.Parse(row.GetString(1))!);
            Assert.False(row.Read());
        }
        var pins = summary["pins"]!["checkpoints"]!.AsArray();
        Assert.Empty(pins[0]!["assessmentIds"]!.AsArray());
        Assert.Null(pins[0]!["parserDigest"]);
        pins[0]!["parserDigest"] = pins[1]!["parserDigest"]!.GetValue<string>();
        var json = summary.ToJsonString();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE ReviewReports SET SummaryJson = $json, SummaryDigest = $digest WHERE ReportId = $id;";
        update.Parameters.AddWithValue("$json", json);
        update.Parameters.AddWithValue("$digest",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        update.Parameters.AddWithValue("$id", reportId);
        Assert.Equal(1, update.ExecuteNonQuery());
    }

    private void ChangeCompounding(string draft)
    {
        var composed = ProposalCommands.ComposeIntent(new(_project.FwDataPath, MotifProductVersion.CurrentText, draft,
            "compose-set-no-default-compounding",
            "{\"expectedNoDefaultCompounding\":true,\"noDefaultCompounding\":false}"), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
    }

    private void MakeTheCurrentAssessmentStale()
    {
        var assessed = AssessCommand.Assess(new AssessRequest(_project.FwDataPath,
            new SelectionRequest(true, [], [], false, null), MaxWords: "all"), _project.ManagedRoot, _parser, null,
            CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        var id = assessed.Value!.Measurements.Single(item => item.Kind == "Correctness").AssessmentId;
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        new AssessmentRepository(database).PromoteToCurrent(id);
        var token = JsonNode.Parse(new AssessmentRepository(database).GetHeader(id)!.BaselineToken)!.AsObject();
        var digests = token.Select(item => item.Key).Where(key => key.EndsWith("Digest", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(digests);
        foreach (var key in digests) token[key] = "sha256:" + new string('a', 64);
        Execute(database, "UPDATE Assessments SET BaselineToken = $value WHERE AssessmentId = $id", token.ToJsonString(), id);
    }

    private void RewriteAffected(string jobId, string reason)
    {
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var input = JsonNode.Parse(new JobRepository(database).Get(jobId)!.InputJson)!.AsObject();
        if (reason == "unknown") input.Remove("affected");
        else if (reason == "failed") input["affected"]!["Universe"] = TrialUniverse.WholeCorpus;
        else input["affected"]!["NoBaselineRow"] = 1;
        Execute(database, "UPDATE JobPayloads SET InputJson = $value WHERE JobId = $id", input.ToJsonString(), jobId);
    }

    private static void Execute(MotifDatabase database, string sql, string value, string id)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAWorkedOutEmptySetParsesNoWord(bool wholeCorpus)
    {
        var (proposalId, jobId, log) = await Trial(wholeCorpus);

        Assert.Equal(wholeCorpus, File.Exists(log));
        if (wholeCorpus) return;
        var read = TrialReviewReads.ReadJobAfterWait(_project.FwDataPath, MotifProductVersion.CurrentText, proposalId,
            jobId, TimeSpan.FromMinutes(1));
        Assert.Equal(TrialGateState.Unmeasured, Assert.IsType<AvailableTrialResult>(read.Value).Report.Gate?.State);
    }

    private async Task<(string ProposalId, string JobId, string WordsLog)> Trial(bool wholeCorpus)
    {
        var path = _project.FwDataPath;
        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(path, version, "drop-text", "drop-text"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var composed = ProposalCommands.ComposeIntent(new(path, version, "drop-text", "compose-delete-text",
            "{\"text\":\"" + CanonicalId.FromGuid(_extraText).Value + "\",\"expectedTitle\":\"Extra Text\"}"),
            TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "drop-text", "Drop the extra Text", "It is not part of the evidence.");
        var log = Path.Combine(_project.ManagedRoot, "batch-words.log");
        FakeParser.BehaveBesideExecutable(_parser, new { batchWordsLogPath = log });
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_project.ManagedRoot));

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(path, version, created.Value!.ProposalId,
            wholeCorpus ? TrialUniverse.ScopeAll : null, NoBackground: true), _project.ManagedRoot, _parser, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        var affected = trial.Value!.Affected!;
        Assert.Equal(wholeCorpus ? TrialUniverse.WholeCorpus : TrialUniverse.Affected, affected.Universe);
        Assert.Equal(wholeCorpus, affected.Count > 0);
        runner.Start(path);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(path, trial.Value.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(path));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);

        return (created.Value.ProposalId, trial.Value.Job.JobId, log);
    }
}
