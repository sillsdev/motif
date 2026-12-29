using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Contract.Model;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialDraftRevisionTests : IDisposable
{
    private const string ProductVersion = "1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.Tests.CommandScratch", Guid.NewGuid().ToString("N"));
    private readonly string _fwDataPath;
    private readonly string _firstSense;
    private readonly string _secondSense;

    public TrialDraftRevisionTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
        _firstSense = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        _secondSense = CanonicalId.FromGuid(pristine.Seed.SecondSenseId).Value;
    }

    [Fact]
    public void ATrialOfADraftThatChangedSinceTheCallerReadItQueuesNothing()
    {
        var draftId = NewDraftWithOneGloss("stale-trial");

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, draftId,
            Words: ["word"], ExpectedDraftRevision: "sha256:stale"));

        Assert.Equal("draft.revision-conflict", queued.Refusal?.Code);
        Assert.Equal(0L, CountTrialJobs());
    }

    [Fact]
    public void ATrialOfADraftAtTheExpectedRevisionIsQueued()
    {
        var draftId = NewDraftWithOneGloss("current-trial");
        string revision;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            revision = DraftRevision.Compute(new ProposalRepository(database).GetDraft("current-trial").ProposalJson);

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, draftId,
            Words: ["word"], ExpectedDraftRevision: revision));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Equal(1L, CountTrialJobs());
    }

    [Fact]
    public void AnEditedDraftsQueuedDryRunAndTrialBothKeepTheQueuedContent()
    {
        var id = NewDraftWithOneGloss("frozen");
        var (dryRun, trial) = QueuedInputs(id);

        AddGloss("frozen", "another gloss");

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.Single(DryRunJobInput.Parse(dryRun).Load(database).Proposal.Validate().Operations);
        Assert.Single(TrialJobInput.Parse(trial).Load(database).Proposal.Validate().Operations);
    }

    [Fact]
    public void AnAnswerAddedAfterQueueingIsNotInWhatTheJobRuns()
    {
        var id = NewDraftWithOneGloss("answered");
        string before;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            before = DraftDocument.CanonicalProposalJson(new ProposalRepository(database).GetDraft("answered"));
        var (dryRun, trial) = QueuedInputs(id);

        using var later = ProjectMotifDatabase.Open(_fwDataPath);
        var proposals = new ProposalRepository(later);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var draft = JsonSerializer.Deserialize<DraftDocument>(proposals.GetDraft("answered").ProposalJson!, options)!;
        draft.ContractVersions["analysis"] = "1.0";
        draft.Operations.Add(new DraftOperation
        {
            OperationId = CanonicalId.Mint("operation/").Value,
            Kind = AnswerOperations.RecordKind,
            Target = CanonicalId.Mint("lexSense/").Value,
        });
        proposals.SaveDraft("answered", JsonSerializer.Serialize(draft, options));

        Assert.Equal(before, DryRunJobInput.Parse(dryRun).Load(later).Proposal.ProposalJson);
        Assert.Equal(before, TrialJobInput.Parse(trial).Load(later).Proposal.ProposalJson);
    }

    [Fact]
    public void AJobInputStaysTheSameSizeAsItsProposalGrows()
    {
        var id = NewDraftWithOneGloss("growing");
        var small = QueuedInputs(id);
        for (var index = 0; index < 20; index++) AddGloss("growing", "gloss " + index);

        var large = QueuedInputs(id);

        Assert.Equal(small.DryRun.Length, large.DryRun.Length);
        Assert.Equal(WithoutTimes(small.Trial).Length, WithoutTimes(large.Trial).Length);
        Assert.DoesNotContain("operations", large.DryRun + large.Trial, StringComparison.Ordinal);

        // The measured seconds take more or fewer digits from one run to the next.
        static string WithoutTimes(string trialInput)
        {
            var input = JsonNode.Parse(trialInput)!.AsObject();
            input.Remove("cliPhases");
            return input.ToJsonString();
        }
    }

    private (string DryRun, string Trial) QueuedInputs(string id)
    {
        var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));
        var trial = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id, Words: ["word"]));
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var jobs = new JobRepository(database);
        return (jobs.Get(dryRun.Value!.JobId)!.InputJson, jobs.Get(trial.Value!.JobId)!.InputJson);
    }

    [Fact]
    public void ADryRunInputQueuedByAnotherBuildIsRefusedWithQueueItAgain()
    {
        const string older = """
            {"schemaVersion":1,"proposal":{"ProposalId":"p","IntentDigest":"i","ProposalJson":"{}","ContentSha256":"c"},
             "prerequisites":[],"sourceBaseline":null}
            """;

        var refused = Assert.Throws<InvalidDataException>(() => DryRunJobInput.Parse(older));

        Assert.Contains("Queue it again", refused.Message, StringComparison.Ordinal);
    }

    private void AddGloss(string draftName, string gloss) =>
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion,
            draftName, _secondSense, "en", gloss), TestActors.Person).Succeeded);

    [Fact]
    public void ADryRunQueuedAfterThePublishedBaselineWasMovedAsideBindsNoSourceAndWaitsForACapture()
    {
        var id = NewDraftWithOneGloss("moved-aside");
        var root = MachineScope.UniqueScratch("motif-dryrun-root-");
        try
        {
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), root).Succeeded);
            var bound = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));
            Assert.True(bound.Succeeded, bound.Refusal?.Message);
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var jobs = new JobRepository(database);
            Assert.NotNull(DryRunJobInput.Parse(jobs.Get(bound.Value!.JobId)!.InputJson).SourceBaseline);

            Directory.Delete(Path.Combine(root, "baselines"), recursive: true);
            var unbound = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));

            Assert.True(unbound.Succeeded, unbound.Refusal?.Message);
            Assert.Null(DryRunJobInput.Parse(jobs.Get(unbound.Value!.JobId)!.InputJson).SourceBaseline);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void WaitingOnADryRunNeverReadsTheBaselineFileTheRunnerOpensExclusively()
    {
        var id = NewDraftWithOneGloss("wait-no-read");
        var root = MachineScope.UniqueScratch("motif-wait-root-");
        try
        {
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var queued = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));
            Assert.True(queued.Succeeded, queued.Refusal?.Message);

            // The runner opens the Baseline exclusively; a wait that hashed it would fail on that open.
            using var held = new FileStream(captured.Value!.FwDataPath, FileMode.Open, FileAccess.Read, FileShare.None);
            var shown = JobCommands.ShowForWait(new ShowJobRequest(_fwDataPath, queued.Value!.JobId, ProductVersion),
                JobCommands.DryRunKind, id, trackExecution: false);

            Assert.True(shown.Succeeded, shown.Refusal?.Code + ": " + shown.Refusal?.Message);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void ADryRunOrTrialQueuedAfterTheProjectWasSavedAgainIsRefusedNamingTheCapture()
    {
        var id = NewDraftWithOneGloss("saved-since");
        var root = MachineScope.UniqueScratch("motif-stale-root-");
        try
        {
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            File.SetLastWriteTimeUtc(_fwDataPath, captured.Value!.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

            var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));
            var trial = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id, Words: ["word"]));

            Assert.Equal("change.refresh-required", dryRun.Refusal?.Code);
            Assert.Contains("baseline capture", dryRun.Refusal!.Message);
            Assert.Equal("change.refresh-required", trial.Refusal?.Code);
            Assert.Equal(0L, CountTrialJobs());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void AfterASaveSuchAsMotifsOwnApplyTheNextDryRunNeedsANewCaptureAndThenRuns()
    {
        var id = NewDraftWithOneGloss("save-then-capture");
        var root = MachineScope.UniqueScratch("motif-stale-root-");
        try
        {
            var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), root);
            Assert.True(first.Succeeded, first.Refusal?.Message);
            File.SetLastWriteTimeUtc(_fwDataPath, first.Value!.SourceLastWriteUtc.AddMinutes(5).UtcDateTime);

            var refused = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));
            Assert.Equal("change.refresh-required", refused.Refusal?.Code);

            var second = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), root);
            Assert.True(second.Succeeded, second.Refusal?.Message);
            var accepted = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, ProductVersion, id));
            Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void ATrialWithNoWordsNamedOfAGrammarChangeMeasuresTheDefaultSelection()
    {
        var id = NewDraftWithOneGloss("grammar-scope");

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson);
        Assert.Null(input.Words);
        Assert.False(input.AllWords);
    }

    [Fact]
    public void ALargeWordListIsStoredBesideTheStoreAndNeverInlineInTheJobInput()
    {
        var id = NewDraftWithOneGloss("large-list");
        var words = Enumerable.Range(0, 20000).Select(index => $"word{index:D6}").ToArray();

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id, Words: words));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson);
        Assert.Null(input.Words);
        Assert.Equal(words.Order(StringComparer.Ordinal), JobWordLists.Read(database, input.WordList!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ATrialRecordsTheParserItsEnqueuerExpects()
    {
        var id = NewDraftWithOneGloss("pinned-trial");
        var parser = FakeParser.CopyReportingVersion(
            Path.Combine(_root, "pin"), "0.8.8");
        FakeParser.ReadVersion(parser);

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id,
            Words: ["word"]), parser);

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var inputJson = new JobRepository(database).Get(queued.Value!.JobId)!.InputJson;
        var expected = ParserIdentity.Read(parser)!;
        Assert.Equal(expected.Key, JobParserPin.KeyOf(inputJson));
        using var document = System.Text.Json.JsonDocument.Parse(inputJson);
        var pin = document.RootElement.GetProperty("parserIdentity");
        Assert.Equal("0.8.8", pin.GetProperty("version").GetString());
        Assert.Equal(expected.Sha256, pin.GetProperty("sha256").GetString());
        Assert.Equal(parser, pin.GetProperty("path").GetString());
        Assert.Equal(["word"], TrialJobInput.Parse(inputJson).Words);
    }

    [Fact]
    public void ATrialQueuedWithNoParserNamedIsPinnedToNone()
    {
        var id = NewDraftWithOneGloss("unpinned-trial");

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id,
            Words: ["word"]));

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.Null(JobParserPin.KeyOf(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson));
    }

    [Fact]
    public void AParserThatCannotBeIdentifiedStillPinsTheTrialByItsBytes()
    {
        var id = NewDraftWithOneGloss("unidentifiable-trial");
        var broken = Path.Combine(_root, "broken");
        File.WriteAllText(broken, "not an executable");

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id,
            Words: ["word"]), broken);

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var pin = JobParserPin.Read(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson)!;
        Assert.Equal(ParserIdentity.Read(broken)!.Sha256, pin.Key);
        Assert.Equal("unknown", pin.Version);
    }

    [Fact]
    public void AJobFailedBecauseItsParserIsGoneShowsItsCodeAndWaitReturnsItAtOnce()
    {
        var id = NewDraftWithOneGloss("stranded-trial");
        var parser = FakeParser.CopyReportingVersion(
            Path.Combine(_root, "stranded"), "0.8.8");
        FakeParser.ReadVersion(parser);
        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id,
            Words: ["word"]), parser);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var jobs = new JobRepository(database);
            var job = jobs.Get(queued.Value!.JobId)!;
            jobs.Transition(job.JobId, SIL.Motif.Contract.Jobs.JobStatus.Failed, job.Version,
                SIL.Motif.Contract.Jobs.JobFailureCategory.Infrastructure,
                JobParserPin.UnavailableResult(JobParserPin.Read(job.InputJson)!));
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(_fwDataPath, queued.Value!.JobId,
            ProductVersion, TimeSpan.FromSeconds(60)));

        Assert.True(started.Elapsed < Wait.Scaled(TimeSpan.FromSeconds(10)), "the wait took " + started.Elapsed);
        Assert.True(waited.Succeeded, waited.Refusal?.Message);
        Assert.Equal(SIL.Motif.Contract.Jobs.JobStatus.Failed, waited.Value!.Status);
        Assert.Equal("job.parser-unavailable", waited.Value.FailureCode);
        Assert.Contains("Run the Trial again", waited.Value.FailureDetail);
        Assert.Contains("0.8.8", waited.Value.FailureDetail);
    }

    [Fact]
    public void AFailedTrialWithNoCodeStillCarriesItsFailureReasonAndTheUnfinishedMessageQuotesIt()
    {
        var id = NewDraftWithOneGloss("uncoded-failure");
        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id, Words: ["word"]));
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var jobs = new JobRepository(database);
            var job = jobs.Get(queued.Value!.JobId)!;
            jobs.Transition(job.JobId, SIL.Motif.Contract.Jobs.JobStatus.Failed, job.Version,
                SIL.Motif.Contract.Jobs.JobFailureCategory.Unknown,
                """{"detail":"The Proposal no longer fits the project."}""");
        }

        var shown = JobCommands.Show(new ShowJobRequest(_fwDataPath, queued.Value!.JobId, ProductVersion));

        Assert.Null(shown.Value!.FailureCode);
        Assert.Equal("The Proposal no longer fits the project.", shown.Value.FailureDetail);
        Assert.Contains("The Proposal no longer fits the project",
            SIL.Motif.Commands.Review.TrialReviewReads.UnfinishedReason(shown.Value), StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialKeepsTheWordsItsCallerNamedEvenForAGrammarChange()
    {
        var id = NewDraftWithOneGloss("named-scope");

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(_fwDataPath, ProductVersion, id,
            Words: ["word"]));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        Assert.Equal(["word"],
            TrialJobInput.Parse(new JobRepository(database).Get(queued.Value!.JobId)!.InputJson).Words);
    }

    private string NewDraftWithOneGloss(string draftName)
    {
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draftName, null), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(
            _fwDataPath, ProductVersion, draftName, _firstSense, "en", "a gloss"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        return created.Value!.ProposalId;
    }

    private long CountTrialJobs()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = $kind;";
        command.Parameters.AddWithValue("$kind", JobCommands.TrialKind);
        return (long)command.ExecuteScalar()!;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
