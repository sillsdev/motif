using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.AppliedLog;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProposalShowAppliedTests(PristineProjectFixture pristine)
{
    private static string Version => MotifProductVersion.CurrentText;

    private (string Path, string Id, Guid Sense) Finalized(string name)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var sense = pristine.Seed.FirstSenseId;
        var created = ProposalCommands.New(new NewDraftRequest(path, Version, name, name), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, Version, name,
            CanonicalId.FromGuid(sense).Value, "en", "after gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, name, name, "Why " + name + " is right.");
        Assert.True(DraftRationale.Finalize(new FinalizeRequest(path, Version, name)).Succeeded);
        return (path, created.Value!.ProposalId, sense);
    }

    private static void RecordApply(string path, string id, Guid sense, string mode, AppliedTrial? trial = null,
        bool writeAppliedLog = true)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var proposal = CanonicalId.Parse(id);
        var digest = repository.Get(proposal).IntentDigest!;
        var effect = new ExpectedEffect(CanonicalId.FromGuid(sense), "lexical/sense/gloss",
            new Dictionary<string, string> { ["en"] = "before gloss" },
            new Dictionary<string, string> { ["en"] = "after gloss" });
        repository.RecordAppliedReceipt(new Receipt(proposal, digest, false, "baseline", "applied", [effect], "sha256:effect",
            new AppliedLogEntry(proposal.ToGuid(), 1, "2026-11-19T10:00:00Z", "tester", digest[7..], "My message", mode))
        { Trial = trial, FirstTrialUtc = trial is null ? null : "2026-11-18T09:00:00Z" });
        if (writeAppliedLog)
            AppendAppliedLogEntry(path, proposal.ToGuid(), digest[7..], mode);
    }

    private static void AppendAppliedLogEntry(string fwDataPath, Guid proposalId, string intentDigestHex, string mode)
    {
        var xml = File.ReadAllText(fwDataPath);
        const string closing = "</languageproject>";
        var entry = $"""
            <rt class="CmResource" guid="{Guid.NewGuid():D}" ownerguid="{Guid.NewGuid():D}">
            <Name>
            <Uni>Motif|2|20261119T100000Z|tester|{intentDigestHex}|{mode}|My message</Uni>
            </Name>
            <Version val="{proposalId:D}" />
            </rt>
            """;
        var at = xml.LastIndexOf(closing, StringComparison.Ordinal);
        Assert.True(at >= 0, "Expected </languageproject> in fixture fwdata.");
        File.WriteAllText(fwDataPath, xml.Insert(at, entry + "\n"));
    }

    [Fact]
    public void AnAppliedProposalShowsWhatItChangedBeforeAndAfterAsRecordedAtApply()
    {
        var (path, id, sense) = Finalized("applied-record");
        RecordApply(path, id, sense, "person");

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal("applied", shown.Value!.Status);
        var record = shown.Value.AppliedRecord!;
        Assert.Equal(("2026-11-19T10:00:00Z", "person", "My message", "tester"),
            (record.AppliedUtc, record.Mode, record.Message, record.User));
        var effect = Assert.Single(record.Effects);
        Assert.Equal((CanonicalId.FromGuid(sense).Value, "lexical/sense/gloss"), (effect.Target, effect.Field));
        Assert.Equal("before gloss", effect.Before["en"]);
        Assert.Equal("after gloss", effect.After["en"]);
        Assert.Empty(record.Evidence);
    }

    private static System.Text.Json.Nodes.JsonObject ReadTrial(ProposalTrialRequest request)
    {
        var read = ProposalTrialReads.Run(request, TestActors.Person);
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return System.Text.Json.Nodes.JsonNode.Parse(read.Value!.Json)!.AsObject();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProposalTrialOnAnAppliedProposalAnswersWithTheTrialTheReceiptKept(bool latest)
    {
        var (path, id, sense) = Finalized("applied-trial-" + latest);
        RecordApply(path, id, sense, "person", new AppliedTrial("job/kept", TrialStandingKind.Current, null, "green",
            DateTimeOffset.Parse("2026-11-18T09:30:00Z", System.Globalization.CultureInfo.InvariantCulture)));

        var answer = ReadTrial(new ProposalTrialRequest(path, id, Latest: latest));

        Assert.Equal("proposal-applied", answer["state"]!.GetValue<string>());
        Assert.Equal("2026-11-19T10:00:00Z", answer["appliedUtc"]!.GetValue<string>());
        Assert.Equal("job/kept", answer["trial"]!["jobId"]!.GetValue<string>());
        Assert.Equal("green", answer["trial"]!["gate"]!.GetValue<string>());
        Assert.NotNull(answer["receiptId"]);
        Assert.DoesNotContain("motif_trial", answer.ToJsonString());
    }

    [Fact]
    public void ProposalTrialOnAnAppliedProposalWithoutKeptFactsStillSaysItWasApplied()
    {
        var (path, id, _) = Finalized("applied-trial-unrecorded");
        using (var database = ProjectMotifDatabase.Open(path))
            new ProposalRepository(database).SetStatus(CanonicalId.Parse(id), "applied", null);

        var answer = ReadTrial(new ProposalTrialRequest(path, id));

        Assert.Equal("proposal-applied", answer["state"]!.GetValue<string>());
        Assert.Null(answer["appliedUtc"]);
        Assert.Null(answer["trial"]);
        Assert.DoesNotContain("motif_trial", answer.ToJsonString());
    }

    [Fact]
    public void RowsOfAnAppliedProposalAreRefusedAsAlreadyApplied()
    {
        var (path, id, sense) = Finalized("applied-trial-rows");
        RecordApply(path, id, sense, "person");
        var folder = MachineScope.UniqueScratch("motif-applied-rows-");
        try
        {
            Directory.CreateDirectory(folder);
            var written = ProposalTrialReads.Run(new ProposalTrialRequest(path, id, Out: Path.Combine(folder, "rows.jsonl"),
                Select: "rows"), TestActors.Person);
            var open = ProposalTrialReads.Run(new ProposalTrialRequest(path, id, Out: Path.Combine(folder, "open.txt"),
                Select: "open"), TestActors.Person);

            Assert.Equal("proposal.already-applied", written.Refusal?.Code);
            Assert.Contains("query words --project <fwdata> --in <corpus> --at baseline --select form,+parse --no-parse", written.Refusal!.Message, StringComparison.Ordinal);
            Assert.Contains("motif show --project <fwdata> " + id, written.Refusal.Message, StringComparison.Ordinal);
            Assert.Equal("proposal.already-applied", open.Refusal?.Code);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void RowsOfAnAppliedProposalWithRetainedReportNamesItsJobFlag()
    {
        var (path, id, sense) = Finalized("applied-trial-kept-report");
        RecordApply(path, id, sense, "person");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var key = ProjectWorkspaceKey.Compute(new ProjectLocator(path, Path.GetFileNameWithoutExtension(path)));
            using var connection = database.OpenConnection();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO ReviewReports (
                    ReportId, ProjectKey, ProposalId, TrialJobId, ManifestDigest, SummaryJson,
                    SummaryDigest, InputReferencesJson, DetailAvailable, DetailBytes, CreatedUtc)
                VALUES (
                    'rep/kept', $key, $proposalId, 'job/kept-rows', 'sha256:m', '{}',
                    'sha256:s', '{}', 1, 2, '2026-11-18T10:00:00Z');
                """;
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$proposalId", id);
            insert.ExecuteNonQuery();
        }

        var refusal = ProposalTrialReads.AppliedRefusal(path, id);

        Assert.NotNull(refusal);
        Assert.Equal("proposal.already-applied", refusal!.Code);
        Assert.Contains("--job job/kept-rows --select rows --out <file>", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTrialRowsDoesNotSuggestCorrectnessReportForCoverageOnlyAssessment()
    {
        var (path, id, sense) = Finalized("applied-trial-cov-only");
        RecordApply(path, id, sense, "person");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var proposalId = CanonicalId.Parse(id);
            var scope = SIL.Motif.Host.Assess.ScopeCodec.Write(
                new SIL.Motif.Host.Assess.StoredScope.Trial("words", ["sag"], [SIL.Motif.Host.Assess.AssessmentKind.Coverage], null,
                    SIL.Motif.Contract.Assess.ParserWorkLimit.Default));
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                "assess-cov-only", proposalId, null, "pangloss",
                SIL.Motif.Contract.Responses.AssessmentKinds.Coverage, scope, "sha256:scope",
                new SIL.Motif.Host.Assess.AssessmentSubject.Words(SIL.Motif.Host.Corpus.Selection.Create("run", ["sag"]), "whitespace", "1"),
                "{}", "sha256:out", "sha256:sem", "sha256:gram", "fp", "pipe", 0,
                new AssessmentRecordMaterial.Words([], null), "2026-11-18T10:00:00Z"));
        }

        var refusal = ProposalTrialReads.AppliedRefusal(path, id);

        Assert.NotNull(refusal);
        Assert.Equal("proposal.already-applied", refusal!.Code);
        Assert.DoesNotContain("--kind correctness", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("assess-cov-only", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ATrialJobLeftAfterApplyDoesNotAnswerForAnAppliedProposal(bool latest, bool released)
    {
        var (path, id, sense) = Finalized($"applied-left-job-{latest}-{released}");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var key = ProjectWorkspaceKey.Compute(new ProjectLocator(path, Path.GetFileNameWithoutExtension(path)));
            var input = new TrialJobInput(StoredProposalRevision.Content(database, new ProposalRepository(database).Get(CanonicalId.Parse(id)).ProposalJson!), null)
            {
                Affected = new TrialAffected("auto", TrialUniverse.Affected, 1, 2, "sha256:d", null, [],
                    new TrialAffectedMarks(1, 1, 0), new TrialAffectedScreen(ScreenRecords.Backend, 1)),
            };
            var jobs = new JobRepository(database);
            var job = jobs.Create("job/left", key, "trial", System.Text.Json.JsonSerializer.Serialize(input,
                MotifJson.CreateOptions()), JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));
            jobs.Transition(jobs.Transition(job.JobId, JobStatus.Running).JobId, JobStatus.Completed, "{}");
        }
        RecordApply(path, id, sense, "person");
        if (released)
        {
            using var database = ProjectMotifDatabase.Open(path);
            using var lease = ProjectParseLease.TryAcquire(database)!;
            SupersededTrialRetention.Run(database, lease, MachineScope.UniqueScratch("motif-applied-release-"));
            Assert.NotNull(new JobRepository(database).Get("job/left"));
        }

        var answer = ReadTrial(new ProposalTrialRequest(path, id, Latest: latest));
        var named = ReadTrial(new ProposalTrialRequest(path, id, JobId: "job/left"));

        Assert.Equal("proposal-applied", answer["state"]!.GetValue<string>());
        Assert.Equal("job", named["state"]!.GetValue<string>());
    }

    [Fact]
    public void ProposalTrialOnAnUnappliedProposalThatWasNeverTriedIsUnchanged()
    {
        var (path, id, _) = Finalized("never-tried");

        var answer = ReadTrial(new ProposalTrialRequest(path, id));

        Assert.Equal("no-trial", answer["state"]!.GetValue<string>());
        Assert.Equal("motif_trial", answer["next"]![0]!["tool"]!.GetValue<string>());
    }

    [Fact]
    public void AProposalThatIsNotAppliedCarriesNoAppliedRecord()
    {
        var (path, id, _) = Finalized("not-applied");

        Assert.Null(ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person).Value!.AppliedRecord);
    }

    [Fact]
    public void AnAppliedProposalWithNoReceiptStillShowsWithoutARecord()
    {
        var (path, id, _) = Finalized("no-receipt");
        using (var database = ProjectMotifDatabase.Open(path))
            new ProposalRepository(database).SetStatus(CanonicalId.Parse(id), "applied", null);

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Null(shown.Value!.AppliedRecord);
    }

    [Fact]
    public void ALegacyReceiptWithoutModeReadsUnknownModeInShowAndAppliedLog()
    {
        var (path, id, sense) = Finalized("legacy-no-mode");
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var proposal = CanonicalId.Parse(id);
            var digest = repository.Get(proposal).IntentDigest!;
            repository.SetStatus(proposal, "applied", null);
            var receiptJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                ProposalId = new { Value = proposal.Value },
                IntentDigest = digest,
                AlreadyApplied = false,
                BaselineKey = "baseline",
                StatusAfter = "applied",
                ActualEffects = new[]
                {
                    new
                    {
                        CanonicalId = new { Value = CanonicalId.FromGuid(sense).Value },
                        Field = "lexical/sense/gloss",
                        Before = new Dictionary<string, string> { ["en"] = "before gloss" },
                        After = new Dictionary<string, string> { ["en"] = "after gloss" },
                    },
                },
                EffectDigest = "sha256:effect",
                AppliedLogEntry = new
                {
                    ProposalId = proposal.ToGuid(),
                    Format = 1,
                    TimestampUtc = "2026-11-19T10:00:00Z",
                    User = "tester",
                    IntentDigest = digest[7..],
                    Description = "Legacy message",
                },
            });
            using var connection = database.OpenConnection();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc)
                VALUES ($receiptId, $id, $digest, $json, '2026-11-19T10:00:00Z');
                """;
            insert.Parameters.AddWithValue("$receiptId", CanonicalId.Mint().Value);
            insert.Parameters.AddWithValue("$id", proposal.Value);
            insert.Parameters.AddWithValue("$digest", digest);
            insert.Parameters.AddWithValue("$json", receiptJson);
            insert.ExecuteNonQuery();

            var logged = ProposalAppliedRecord.ReadAppliedLog(database, key => key == id);
            Assert.Equal("unknown", logged[id].Mode);
        }

        var record = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person).Value!.AppliedRecord!;
        Assert.Equal("unknown", record.Mode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoredPreApplyProjectIsRefusedByProposalTrialAndWarnedByShow(bool latest)
    {
        var (path, id, sense) = Finalized("restored-pre-apply-" + latest);
        var preApply = File.ReadAllBytes(path);
        RecordApply(path, id, sense, "person", new AppliedTrial("job/kept", TrialStandingKind.Current, null, "green",
            DateTimeOffset.Parse("2026-11-18T09:30:00Z", System.Globalization.CultureInfo.InvariantCulture)));
        File.WriteAllBytes(path, preApply);

        var trial = ProposalTrialReads.Run(new ProposalTrialRequest(path, id, Latest: latest), TestActors.Person);

        Assert.False(trial.Succeeded);
        Assert.Equal("apply.applied-not-in-project", trial.Refusal?.Code);
        Assert.Equal("apply.applied-not-in-project", ProposalTrialReads.AppliedRefusal(path, id)?.Code);

        var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.Equal("applied", shown.Value!.Status);
        Assert.NotNull(shown.Value.AppliedRecord);
        Assert.False(shown.Value.AppliedRecord!.InProject);
        var rendered = SIL.Motif.Projection.Rendering.ProjectionTextRenderer.Render(shown.Value);
        Assert.Contains("not found in project's applied log", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void RestoredPreApplyProjectRefusesTrialRowsInsteadOfSayingAlreadyApplied()
    {
        var (path, id, sense) = Finalized("restored-pre-apply-rows");
        RecordApply(path, id, sense, "person", writeAppliedLog: false);
        var folder = MachineScope.UniqueScratch("motif-restored-rows-");
        try
        {
            Directory.CreateDirectory(folder);
            var written = ProposalTrialReads.Run(new ProposalTrialRequest(path, id,
                Out: Path.Combine(folder, "rows.jsonl"), Select: "rows"), TestActors.Person);

            Assert.False(written.Succeeded);
            Assert.Equal("apply.applied-not-in-project", written.Refusal?.Code);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void StaleBaselineOlderThanApplyDoesNotTriggerRestoredProjectWarning()
    {
        var (path, id, sense) = Finalized("stale-baseline-applied");
        var root = MachineScope.UniqueScratch("motif-stale-baseline-");
        try
        {
            var captured = SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
                new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(path, NoBackground: true), root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);

            RecordApply(path, id, sense, "person", new AppliedTrial("job/kept", TrialStandingKind.Current, null, "green",
                DateTimeOffset.Parse("2026-11-18T09:30:00Z", System.Globalization.CultureInfo.InvariantCulture)));

            var answer = ReadTrial(new ProposalTrialRequest(path, id));
            Assert.Equal("proposal-applied", answer["state"]!.GetValue<string>());

            var shown = ProposalCommands.Show(new ShowProposalRequest(path, Version, id), TestActors.Person);
            Assert.True(shown.Succeeded, shown.Refusal?.Message);
            Assert.Null(shown.Value!.AppliedRecord!.InProject);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
