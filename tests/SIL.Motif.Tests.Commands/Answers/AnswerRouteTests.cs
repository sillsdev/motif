using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Answers recorded over every compose route, kept in the Proposal and carried at Apply, against a real project and store.</summary>
public sealed class AnswerRouteTests(
    PristineProjectFixture pristine,
    AnswerRouteTests.SharedAnswerRouteFixture shared)
    : IClassFixture<PristineProjectFixture>, IClassFixture<AnswerRouteTests.SharedAnswerRouteFixture>
{
    public sealed class SharedAnswerRouteFixture : IDisposable
    {
        private readonly string _snapshotRoot = MachineScope.UniqueScratch("motif-answer-route-snapshots-");
        private readonly string _workDir;
        private readonly string _trialSnapshotDir;
        private readonly string _setupSnapshotDir;
        private string? _project;
        private string? _proposal;
        private bool _built;

        public SharedAnswerRouteFixture()
        {
            try
            {
                _workDir = Path.Combine(_snapshotRoot, "work");
                _trialSnapshotDir = Path.Combine(_snapshotRoot, "trial-snapshot");
                _setupSnapshotDir = Path.Combine(_snapshotRoot, "setup-snapshot");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal (string Project, string Proposal, string Draft) RestoreSetup(PristineProjectFixture pristine)
        {
            EnsureBuilt(pristine);
            _ = RestoreDirectory(_setupSnapshotDir, _workDir);
            return (_project!, _proposal!, "answers-0");
        }

        internal (string Project, string Proposal) RestoreTrial(PristineProjectFixture pristine)
        {
            EnsureBuilt(pristine);
            _ = RestoreDirectory(_trialSnapshotDir, _workDir);
            return (_project!, _proposal!);
        }

        private void EnsureBuilt(PristineProjectFixture pristine)
        {
            if (_built) return;
            try
            {
                var copied = pristine.CopyProjectFile();
                var sourceDir = Path.GetDirectoryName(copied)!;
                var fwDataName = Path.GetFileName(copied);
                QuiesceAllDatabases(_workDir);
                if (Directory.Exists(_workDir))
                    Directory.Delete(_workDir, recursive: true);
                CopyDirectory(sourceDir, _workDir);
                var project = Path.Combine(_workDir, fwDataName);
                var proposal = "";
                var stored = ProjectStoreCommand.Run<string>(project, Version, (database, located) =>
                {
                    proposal = ProposalCompareExports.AddTrial(database, located,
                        [new ProposalCompareExports.FormSpec(Word, [], []) { BeforeSignatures = [], AfterSignatures = [Sig(2)] }]);
                    ProposalCompareExports.RecordCurrentBaseline(database, located);
                    return CommandOutcome<string>.Success("");
                });
                Assert.True(stored.Succeeded, stored.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, project, _trialSnapshotDir);
                var reopened = ProposalCommands.Reopen(new ReopenRequest(project, Version, "answers-0", proposal), TestActors.Person);
                Assert.True(reopened.Succeeded, reopened.Refusal?.Message);
                SnapshotDirectoryAtomic(_workDir, project, _setupSnapshotDir);
                _project = project;
                _proposal = proposal;
                _built = true;
            }
            catch
            {
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                TryDeleteDirectory(_trialSnapshotDir);
                TryDeleteDirectory(_setupSnapshotDir);
                _project = null;
                _proposal = null;
                _built = false;
                throw;
            }
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataRel = Path.GetRelativePath(snapshotDir,
                Directory.GetFiles(snapshotDir, "*.fwdata", SearchOption.AllDirectories).Single());
            var workFwDataPath = Path.Combine(workDir, fwDataRel);
            var workStorePath = StorePathFor(workFwDataPath);
            QuiesceAllDatabases(workDir);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
            return workFwDataPath;
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_snapshotRoot);
            TryDeleteDirectory(_snapshotRoot);
        }
    }

    private const string Word = "zzkitu";
    private string? _project;
    private string Project => _project ?? throw new InvalidOperationException("Call Setup() or RestoreTrial() first.");

    private static string Version => MotifProductVersion.CurrentText;

    private static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingSignature Sig(int number) => new([new ReadingMorpheme(Id(number), Id(900001), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null, [])]);

    private string ChangeId => ReadingChangeIds.Of(Word, ReadingChangeIds.Added, Sig(2));

    // A Proposal whose Trial adds a reading to a word the project lacks, reopened as a Draft.
    private (string Proposal, string Draft) Setup()
    {
        var (project, proposal, draft) = shared.RestoreSetup(pristine);
        _project = project;
        return (proposal, draft);
    }

    private string Intent(string decision, string? rationale = null) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["decision"] = decision, ["change"] = ChangeId, ["rationale"] = rationale,
    }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));

    private Proposal Envelope(string draft)
    {
        Proposal? read = null;
        var outcome = ProjectStoreCommand.Run<string>(Project, Version, (database, _) =>
        {
            var record = new ProposalRepository(database).GetDraft(draft);
            read = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(ProposalCommands.DeserializeDraft(record.ProposalJson!)));
            return CommandOutcome<string>.Success("");
        });
        Assert.True(outcome.Succeeded);
        return read!;
    }

    private CommandOutcome<object> Route(string route, string draft, string intent, bool autonomous,
        SIL.Motif.Contract.Requests.Actor? actor = null)
    {
        const string verb = "compose-edit-analysis-decision";
        actor ??= TestActors.Person;
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(intent))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(Project, Version, draft,
                        [new ComposeStepRequest(verb, document.RootElement.Clone())], null, autonomous), actor));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(Project, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + verb + "\",\"intent\":" + intent + "}]}", null, false, autonomous), actor));
            case "intent":
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(Project, Version, draft, verb, intent, null, autonomous), actor));
            default:
                return Erase(ProposalCommands.ComposeEditAnalysisDecision(
                    new ComposeEditAnalysisDecisionRequest(Project, Version, draft, intent, autonomous), actor));
        }
    }

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    [Theory]
    [InlineData("compose", false)]
    [InlineData("compose", true)]
    [InlineData("batch", false)]
    [InlineData("batch", true)]
    [InlineData("intent", false)]
    [InlineData("intent", true)]
    [InlineData("verb", false)]
    [InlineData("verb", true)]
    public void EveryComposeRouteRecordsTheAnswerAsThePersonOrTheAssistant(string route, bool autonomous)
    {
        var (_, draft) = Setup();

        var result = Route(route, draft, Intent("approve"), autonomous);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var record = Assert.Single(AnswerOperations.Records(Envelope(draft)));
        Assert.Equal(autonomous ? AnswerAuthors.Assistant : AnswerAuthors.Person, record.By);
        Assert.Equal(ChangeId, record.Change);
        Assert.False(record.Held);
    }

    [Fact]
    public void RecordingAnAnswerKeepsTheIntentDigestAndMovesTheAnswersDigest()
    {
        var (_, draft) = Setup();
        var before = Envelope(draft);

        Assert.True(Route("compose", draft, Intent("approve"), autonomous: false).Succeeded);

        var after = Envelope(draft);
        Assert.Equal(IntentDigest.Compute(AnswerOperations.WithoutAnswers(before)), IntentDigest.Compute(AnswerOperations.WithoutAnswers(after)));
        Assert.NotEqual(AnswerOperations.Digest(before), AnswerOperations.Digest(after));
    }

    [Fact]
    public void AnAssistantsPromoteIsRefusedWithAStableCode()
    {
        var (_, draft) = Setup();

        var result = Route("compose", draft, JsonSerializer.Serialize(new { promote = true, change = ChangeId }), autonomous: true);

        Assert.Equal(RefusalCodes.AnalysisDecisionPromotePersonOnly, result.Refusal!.Code);
    }

    [Fact]
    public void APromoteWithNothingToPromoteIsRefusedWithAStableCode()
    {
        var (_, draft) = Setup();

        var result = Route("verb", draft, JsonSerializer.Serialize(new { promote = true, change = ChangeId }), autonomous: false);

        Assert.Equal(RefusalCodes.AnalysisDecisionNothingToPromote, result.Refusal!.Code);
    }

    [Fact]
    public void APersonPromotesTheAssistantsAgentApprovalOnAWordTheProjectDoesNotHold()
    {
        var (proposal, draft) = Setup();
        var signature = JsonSerializer.Serialize(Sig(2));
        Store(database => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion(WordTypeKey.Of(Word), Word, signature, CorpusWordOpinionAgents.Assistant, "approve", null, "other-proposal", null)],
            DateTime.UtcNow));

        var result = Route("verb", draft, JsonSerializer.Serialize(new { promote = true, change = ChangeId }), autonomous: false);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var record = Assert.Single(AnswerOperations.Records(Envelope(draft)));
        Assert.Equal((AnswerAuthors.Person, "approve", false), (record.By, record.Decision, record.Held));
        Store(database => AnswerStoreWriter.Carry(database, proposal, Envelope(draft)));
        Store(database => Assert.Contains(new CorpusWordOpinionRepository(database).Standing([WordTypeKey.Of(Word)])[WordTypeKey.Of(Word)],
            row => row.Agent == CorpusWordOpinionAgents.Person && row.Decision == "approve"));
    }

    [Fact]
    public void AnAssistantsCorrectionStaysInTheEnvelopeUntilAPersonAnswersTheChange()
    {
        var (_, draft) = Setup();
        var signature = JsonSerializer.Serialize(Sig(2));
        Store(database => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion(WordTypeKey.Of(Word), Word, signature, CorpusWordOpinionAgents.Person, "approve", null, "other-proposal", null)],
            DateTime.UtcNow));

        var needsReason = Route("compose", draft, Intent("disapprove"), autonomous: true);
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, needsReason.Refusal!.Code);
        Assert.True(Route("compose", draft, Intent("disapprove", "the gloss is wrong"), autonomous: true).Succeeded);

        Assert.Equal(RefusalCodes.ApplyPendingCorrections, ApplyAuthorization.PendingCorrectionsRefusal(Envelope(draft))!.Code);

        Assert.True(Route("compose", draft, Intent("disapprove", "the gloss is wrong"), autonomous: false).Succeeded);
        Assert.Null(ApplyAuthorization.PendingCorrectionsRefusal(Envelope(draft)));
    }

    [Fact]
    public void AResolvedCorrectionIsReadBackFromThePersonsRecordInTheShownProposal()
    {
        var (_, draft) = Setup();
        var signature = JsonSerializer.Serialize(Sig(2));
        Store(database => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion(WordTypeKey.Of(Word), Word, signature, CorpusWordOpinionAgents.Person, "approve", null, "other-proposal", null)],
            DateTime.UtcNow));
        Assert.True(Route("compose", draft, Intent("disapprove", "the gloss is wrong"), autonomous: true).Succeeded);
        Assert.True(Route("compose", draft, Intent("approve"), autonomous: false).Succeeded);

        var record = Assert.Single(AnswerOperations.Records(Envelope(draft)));

        Assert.Equal(AnswerAuthors.Person, record.By);
        Assert.Equal("disapprove", record.ResolvedDecision);
        Assert.Equal("the gloss is wrong", record.ResolvedRationale);
        Assert.Contains("resolvedRationale", record.ToPayload().GetRawText());
    }

    [Fact]
    public void ThePreflightPassesForAnAnswerTheTrialHoldsAndRefusesOneItDoesNot()
    {
        var (proposal, draft) = Setup();
        Assert.True(Route("verb", draft, Intent("approve"), autonomous: false).Succeeded);
        var held = Envelope(draft);
        var stranger = new Proposal(held.ContractVersions, held.ProposalId, held.Requires, [new OperationEnvelope(CanonicalId.Mint(),
            AnswerOperations.RecordKind, target: CanonicalId.Mint(), after: new AnswerRecord(Word, "no-such-change", null, "approve",
                AnswerAuthors.Person, false, "{}").ToPayload())]);

        Assert.Null(Preflight(proposal, held));
        Assert.Equal(RefusalCodes.AnalysisDecisionChangeNotInTrial, Preflight(proposal, stranger)!.Code);
    }

    [Theory]
    [InlineData("verb")]
    [InlineData("intent")]
    public void AnAssistantsDisapproveIsAnAgentDisapprovalTheGateIgnoresUntilApplyAndThenCountsUnlessAPersonApprovedThatReading(string route)
    {
        var (proposal, draft) = Setup();
        Assert.True(Route(route, draft, Intent("disapprove"), autonomous: true).Succeeded);
        Store(database => Assert.DoesNotContain(Word, SIL.Motif.Commands.Review.AmbiguityPatternCover.DisapprovedWords(database, [Word])));

        Store(database => AnswerStoreWriter.Carry(database, proposal, Envelope(draft)));
        Store(database => Assert.Contains(Word, SIL.Motif.Commands.Review.AmbiguityPatternCover.DisapprovedWords(database, [Word])));

        var signature = JsonSerializer.Serialize(Sig(2));
        Store(database => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion(WordTypeKey.Of(Word), Word, signature, CorpusWordOpinionAgents.Person, "approve", null, "person-proposal", null)], DateTime.UtcNow));
        Store(database => Assert.DoesNotContain(Word, SIL.Motif.Commands.Review.AmbiguityPatternCover.DisapprovedWords(database, [Word])));
    }

    [Fact]
    public void AMisspelledAnswerOnAWordTheProjectDoesNotHoldStagesADecisionParagraphAndCarryWritesNoStoreRow()
    {
        var (proposal, draft) = Setup();
        Assert.True(Route("verb", draft, Intent("misspelled"), autonomous: false).Succeeded);
        var envelope = Envelope(draft);

        Assert.Contains(envelope.Operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsOperationKinds.Create);
        Assert.Contains(envelope.Operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsTagOperationKinds.Add);
        Store(database => AnswerStoreWriter.Carry(database, proposal, envelope));
        Store(database => Assert.Null(new WordTypeDispositionRepository(database).Get(Word)));
    }

    [Fact]
    public void AnOlderProposalsAnswerDoesNotComeBackWhenItIsAppliedAgain()
    {
        var (first, firstDraft) = Setup();
        Assert.True(Route("verb", firstDraft, Intent("approve"), autonomous: false).Succeeded);
        var olderEnvelope = Envelope(firstDraft);
        Store(database => AnswerStoreWriter.Carry(database, first, olderEnvelope));
        var signature = JsonSerializer.Serialize(Sig(2));
        Store(database => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion(WordTypeKey.Of(Word), Word, signature, CorpusWordOpinionAgents.Person, "disapprove", null, "newer-proposal", null)],
            DateTime.UtcNow));

        Store(database => AnswerStoreWriter.Carry(database, first, olderEnvelope));

        Store(database => Assert.Equal("disapprove", Assert.Single(
            new CorpusWordOpinionRepository(database).Standing([WordTypeKey.Of(Word)])[WordTypeKey.Of(Word)]).Decision));
    }

    private void Disposition(DispositionCategory category, string? intended, string by)
    {
        var draft = "seed-" + Guid.NewGuid().ToString("N")[..8];
        var actor = by == CorpusWordOpinionAgents.Assistant ? TestActors.Mcp : TestActors.Person;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project!, Version, draft, "seed"), actor).Succeeded);
        var staged = WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(_project!, Version, [Word],
            DispositionCategories.Wire(category), "seed", intended, Replace: true, RecordedBy: by, DraftName: draft), actor);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.True(DraftRationale.Write(_project!, Version, draft, "Seed disposition.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_project!, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(_project!, Version, finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(Path.GetDirectoryName(_project!)!, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(_project!, Version, finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private WordTypeDisposition? Standing() =>
        WordTypeDispositionCommands.Show(new ShowDispositionRequest(_project!, Version, Word)).Value?.Current;

    [Fact]
    public void AnAssistantsMisspelledAnswerNeverEndsAPersonsMisspellingOrItsIntendedForm()
    {
        var (proposal, draft) = Setup();
        Disposition(DispositionCategory.Misspelling, "kitu", "person");

        Assert.True(Route("compose", draft, Intent("misspelled"), autonomous: true).Succeeded);
        var envelope = Envelope(draft);
        Assert.Null(ApplyAuthorization.PendingCorrectionsRefusal(envelope));
        Store(database => AnswerStoreWriter.Carry(database, proposal, envelope));

        var standing = Standing()!;
        Assert.Equal((DispositionCategories.Wire(DispositionCategory.Misspelling), "person"), (standing.Category, standing.RecordedBy));
        Assert.Equal("kitu", standing.Intended);
    }

    [Fact]
    public void AnAssistantsMisspelledAnswerAgainstAPersonsAbbreviationIsACorrectionAndBlocksApply()
    {
        var (proposal, draft) = Setup();
        Disposition(DispositionCategory.Abbreviation, null, "person");

        var bare = Route("compose", draft, Intent("misspelled"), autonomous: true);
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, bare.Refusal!.Code);
        Assert.True(Route("compose", draft, Intent("misspelled", "it is not an abbreviation"), autonomous: true).Succeeded);

        var envelope = Envelope(draft);
        Assert.Equal(RefusalCodes.ApplyPendingCorrections, ApplyAuthorization.PendingCorrectionsRefusal(envelope)!.Code);
        Assert.DoesNotContain(envelope.Operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsOperationKinds.Create);
        Store(database => AnswerStoreWriter.Carry(database, proposal, envelope));
        Assert.Equal(DispositionCategories.Wire(DispositionCategory.Abbreviation), Standing()!.Category);
    }

    [Fact]
    public void AnAutonomousCarryNeverWritesWordTypeDispositionsToTheStore()
    {
        var (proposal, _) = Setup();
        Disposition(DispositionCategory.OtherLanguage, null, "person");
        var assistant = new AnswerRecord(Word, "c1", null, AnswerDecisions.Misspelled, AnswerAuthors.Assistant, false, "{}");
        var envelope = new Proposal(new Dictionary<string, string>(), CanonicalId.Mint(), null, [new OperationEnvelope(CanonicalId.Mint(),
            AnswerOperations.RecordKind, target: CanonicalId.Mint(), after: assistant.ToPayload())]);

        Store(database => AnswerStoreWriter.Carry(database, proposal, envelope));

        Assert.Equal((DispositionCategories.Wire(DispositionCategory.OtherLanguage), "person"), (Standing()!.Category, Standing()!.RecordedBy));
        Store(database => Assert.Null(new WordTypeDispositionRepository(database).Get(Word)));
    }

    [Fact]
    public void AnAssistantsMisspelledAgainstAPersonsApprovalOfAnotherReadingIsACorrection()
    {
        var (proposal, draft) = Setup();
        Store(database => new CorpusWordOpinionRepository(database).Record(
            [new CorpusWordOpinion(WordTypeKey.Of(Word), Word, JsonSerializer.Serialize(Sig(3)), CorpusWordOpinionAgents.Person, "approve", null, "other-proposal", null)],
            DateTime.UtcNow));

        var bare = Route("compose", draft, Intent("misspelled"), autonomous: true);
        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, bare.Refusal!.Code);
        Assert.True(Route("compose", draft, Intent("misspelled", "it is a typo"), autonomous: true).Succeeded);

        var envelope = Envelope(draft);
        Assert.Equal(RefusalCodes.ApplyPendingCorrections, ApplyAuthorization.PendingCorrectionsRefusal(envelope)!.Code);
        Store(database => AnswerStoreWriter.Carry(database, proposal, envelope));
        Assert.Null(Standing());
    }

    [Fact]
    public void AnAssistantsMisspelledIsACorrectionWhenAPersonsUnappliedAnswerInTheSameDraftApprovesTheWord()
    {
        var (_, draft) = Setup();
        Assert.True(Route("compose", draft, Intent("approve"), autonomous: false).Succeeded);

        var bare = Route("compose", draft, Intent("misspelled"), autonomous: true);

        Assert.Equal(RefusalCodes.AnalysisDecisionRationaleRequired, bare.Refusal?.Code);
        Assert.True(Route("compose", draft, Intent("misspelled", "it is a typo"), autonomous: true).Succeeded);
    }

    [Fact]
    public void APersonsMisspelledAnswerKeepsTheIntendedFormOfAStandingMisspelling()
    {
        var (_, draft) = Setup();
        Disposition(DispositionCategory.Misspelling, "kitu", "person");
        Assert.True(Route("compose", draft, Intent("misspelled"), autonomous: false).Succeeded);

        var note = Envelope(draft).Operations
            .First(op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsAppendOperationKinds.Append)
            .After!.Value.GetProperty("paragraphs")[0].GetProperty("segments")[0].GetProperty("notes")[0].GetProperty("text").GetString()!;
        Assert.Contains("Intended form: kitu", note, StringComparison.Ordinal);
    }

    [Fact]
    public void APersonsMisspelledAnswerDoesNotInheritTheIntendedFormOfAnAssistantsRow()
    {
        var (_, draft) = Setup();
        Disposition(DispositionCategory.Misspelling, "kitu", CorpusWordOpinionAgents.Assistant);
        var routed = Route("compose", draft, Intent("misspelled"), autonomous: false);
        Assert.True(routed.Succeeded, routed.Refusal?.Message);

        var note = Envelope(draft).Operations
            .First(op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsAppendOperationKinds.Append)
            .After!.Value.GetProperty("paragraphs")[0].GetProperty("segments")[0].GetProperty("notes")[0].GetProperty("text").GetString()!;
        Assert.DoesNotContain("Intended form:", note, StringComparison.Ordinal);
        Assert.Contains("Decided by: a person", note, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssistantsAgreeingRationaleOnAPersonsRowIsMarkedAsTheAssistants()
    {
        var (_, draft) = Setup();
        Disposition(DispositionCategory.Misspelling, "kitu", "person");
        var routed = Route("compose", draft, Intent("misspelled", "the corpus spells it kitu"), autonomous: true);
        Assert.True(routed.Succeeded, routed.Refusal?.Message);

        var note = Envelope(draft).Operations
            .First(op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsAppendOperationKinds.Append)
            .After!.Value.GetProperty("paragraphs")[0].GetProperty("segments")[0].GetProperty("notes")[0].GetProperty("text").GetString()!;
        Assert.Contains("Decided by: an agent", note, StringComparison.Ordinal);
        Assert.Contains("the corpus spells it kitu", note, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplacingAMisspelledAnswerInTheSameDraftRemovesItsParagraphTagAndSpellingOps()
    {
        var (_, draft) = Setup();
        var first = Route("compose", draft, Intent("misspelled"), autonomous: false);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Contains(Envelope(draft).Operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsOperationKinds.Create);
        Assert.Contains(Envelope(draft).Operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsTagOperationKinds.Add);
        Assert.Contains(Envelope(draft).Operations, op => op.Kind == SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.SetSpellingStatus);

        var replaced = Route("compose", draft, Intent("approve"), autonomous: false);
        Assert.True(replaced.Succeeded, replaced.Refusal?.Message);
        var operations = Envelope(draft).Operations;
        Assert.DoesNotContain(operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsOperationKinds.Create);
        Assert.DoesNotContain(operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsTagOperationKinds.Add);
        Assert.DoesNotContain(operations, op => op.Kind == SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.SetSpellingStatus);
    }

    [Fact]
    public void AGroupMisspelledAnswerMatchingMultipleChangesBatchesIntoOneTextCreateAndAppliesCleanly()
    {
        var (project, _) = shared.RestoreTrial(pristine);
        _project = project;
        var proposal = "";
        var stored = ProjectStoreCommand.Run<string>(project, Version, (database, located) =>
        {
            proposal = ProposalCompareExports.AddTrial(database, located,
            [
                new ProposalCompareExports.FormSpec("alphaone", [], []) { BeforeSignatures = [], AfterSignatures = [Sig(2)] },
                new ProposalCompareExports.FormSpec("betatwo", [], []) { BeforeSignatures = [], AfterSignatures = [Sig(2)] },
            ]);
            ProposalCompareExports.RecordCurrentBaseline(database, located);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        var draft = "group-misspelled";
        Assert.True(ProposalCommands.Reopen(new ReopenRequest(project, Version, draft, proposal), TestActors.Person).Succeeded);
        var group = ReadingChangeIds.GroupOf("added", Sig(2));

        var answered = ProposalCommands.ComposeAnswers(project, Version, draft,
            [new SIL.Motif.Runner.Composers.AnswerIntent("misspelled", null, group, "group typo", false)], TestActors.Person);
        Assert.True(answered.Succeeded, answered.Refusal?.Message);
        var envelope = Envelope(draft);
        Assert.Single(envelope.Operations, op => op.Kind == SIL.Motif.Runner.Operations.LangProjectTextsOperationKinds.Create);
        Assert.Equal(2, envelope.Operations.Count(op => op.Kind == SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.SetSpellingStatus));

        Assert.True(ProposalCommands.Label(new LabelRequest(project, Version, draft, "Group misspelled answers")).Succeeded);
        Assert.True(DraftRationale.Write(project, Version, draft, "Group misspelled answers.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(project, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(project, Version, finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(Path.GetDirectoryName(project)!, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(project, Version, finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal("misspelling", WordTypeDispositionCommands.Show(new ShowDispositionRequest(project, Version, "alphaone")).Value!.Current!.Category);
        Assert.Equal("misspelling", WordTypeDispositionCommands.Show(new ShowDispositionRequest(project, Version, "betatwo")).Value!.Current!.Category);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    [InlineData("verb")]
    public void ExplicitAgentActorMarksAssistantOnEveryBatchComposeRoute(string route)
    {
        var (_, draft) = Setup();

        var result = Route(route, draft, Intent("approve"), autonomous: false, TestActors.Agent);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var record = Assert.Single(AnswerOperations.Records(Envelope(draft)));
        Assert.Equal(AnswerAuthors.Assistant, record.By);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    [InlineData("verb")]
    public void ExplicitPersonActorMarksPersonOnEveryComposeRoute(string route)
    {
        var (_, draft) = Setup();

        var result = Route(route, draft, Intent("approve"), autonomous: false, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var record = Assert.Single(AnswerOperations.Records(Envelope(draft)));
        Assert.Equal(AnswerAuthors.Person, record.By);
    }

    [Fact]
    public void AnAnswerOperationWhoseRecordWasRemovedBlocksApplyAndIsNamed()
    {
        var marker = JsonSerializer.SerializeToElement(new { answer = new { change = "gone", by = AnswerAuthors.Person, correction = false } });
        var orphan = new OperationEnvelope(CanonicalId.Mint(), "analysis/wfiAnalysis/addAgentEvaluations", target: CanonicalId.Mint(), extensions: marker);
        var envelope = new Proposal(new Dictionary<string, string>(), CanonicalId.Mint(), null, [orphan]);

        Assert.Equal(RefusalCodes.ApplyOrphanedAnswerOperations, ApplyAuthorization.OrphanedAnswersRefusal(envelope)!.Code);
        Assert.Null(ApplyAuthorization.OrphanedAnswersRefusal(Envelope(Setup().Draft)));
    }

    [Fact]
    public void AnAnswerRecordedAgainstARealFwDataProjectReopensAndVerifies()
    {
        var (project, proposal) = shared.RestoreTrial(pristine);
        _project = project;
        const string draft = "fwdata-smoke";
        Assert.True(ProposalCommands.Reopen(new ReopenRequest(project, Version, draft, proposal), TestActors.Person).Succeeded);
        var recorded = ProposalCommands.ComposeEditAnalysisDecision(
            new ComposeEditAnalysisDecisionRequest(project, Version, draft, Intent("approve"), false), TestActors.Person);
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
        Proposal? envelope = null;
        var read = ProjectStoreCommand.Run<string>(project, Version, (database, _) =>
        {
            var record = new ProposalRepository(database).GetDraft(draft);
            envelope = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(ProposalCommands.DeserializeDraft(record.ProposalJson!)));
            return CommandOutcome<string>.Success("");
        });
        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(ChangeId, Assert.Single(AnswerOperations.Records(envelope!)).Change);
    }

    private Refusal? Preflight(string proposal, Proposal envelope)
    {
        Refusal? refusal = null;
        Store(database => refusal = AnswerStoreWriter.Preflight(database, database.Project, proposal, envelope));
        return refusal;
    }

    private void Store(Action<SIL.Motif.Host.Store.MotifDatabase> use)
    {
        var outcome = ProjectStoreCommand.Run<string>(Project, Version, (database, _) =>
        {
            use(database);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }
}
