using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class AgentChangesArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-agent-changes-" + Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot;
    private readonly PristineProjectFixture _pristine;

    public AgentChangesArgvTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
    }

    [Fact]
    public async Task RemoveAnalysisCommandRecordsAnFittingChange()
    {
        using var cache = _pristine.NewScratch();
        var text = SeededProject.SeedText(cache, _pristine.Seed);
        var project = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        await CaptureBaseline(project);
        var pending = await ReadPending(project);

        var response = CliInProcess.Run(_workerRoot, null, true, "remove-analysis",
            "--project", project, "--expected-revision", pending.Revision,
            "--change-id", "cli-remove-" + Guid.NewGuid().ToString("N"),
            "--wordform-id", CanonicalId.FromGuid(text.AnalysedWordformId).Value,
            "--word", SeededProject.AnalysedWordForm,
            "--analysis-id", CanonicalId.FromGuid(text.ApprovedAnalysisId).Value, "--json");

        var removed = SuccessfulSnapshot(response);
        var change = Assert.Single(removed.Changes);
        Assert.Equal("remove-analysis", change.Kind);
        Assert.Equal("fits", Assert.Single(removed.FitSummary).Status);
    }

    [Fact]
    public async Task AcceptNewSetCommandAddsACandidate()
    {
        using var cache = _pristine.NewScratch();
        var source = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(_pristine.Seed.FirstEntryId);
        var msaId = source.MorphoSyntaxAnalysesOC.First().Guid;
        Guid wordformId = Guid.Empty;
        const string word = "cli-accept-word";
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid);
        var project = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        await CaptureBaseline(project);
        RecordParseAssessment(project, word, _pristine.Seed.FirstLexemeFormId, msaId);
        var pending = await ReadPending(project);

        var response = CliInProcess.Run(_workerRoot, null, true, "accept-new-set",
            "--project", project, "--expected-revision", pending.Revision,
            "--assessment", "cli-accept-assessment", "--wordform-id", CanonicalId.FromGuid(wordformId).Value,
            "--json");

        var accepted = SuccessfulSnapshot(response);
        var change = Assert.Single(accepted.Changes);
        Assert.Equal("add-candidate", change.Kind);
        Assert.Single(change.OperationIds);
    }

    [Fact]
    public async Task PutListRecheckAndRemoveRoundTrip()
    {
        var project = _pristine.CopyProjectFile();
        var wordform = AddWordform(project, "agent-roundtrip-word");
        await CaptureBaseline(project);
        var initial = await ReadPending(project);
        Assert.Equal("none", initial.Revision);
        Assert.Empty(initial.Changes);

        var changeId = "agent-change-" + Guid.NewGuid().ToString("N");
        var put = CliInProcess.Run(_workerRoot, null, true, "put-pending-change", "--project", project,
            "--expected-revision", initial.Revision, "--change-id", changeId,
            "--kind", "incorrect-spelling", "--word", "agent-roundtrip-word",
            "--wordform-id", wordform, "--json");
        var added = SuccessfulSnapshot(put);
        Assert.Contains(added.Changes, change => change.ChangeId == changeId && change.Word == "agent-roundtrip-word");

        var listed = await ReadPending(project);
        Assert.Equal(added.Revision, listed.Revision);
        Assert.Contains(listed.Changes, change => change.ChangeId == changeId);

        AddWordform(project, "agent-roundtrip-unrelated");
        File.SetLastWriteTimeUtc(project, File.GetLastWriteTimeUtc(project).AddMinutes(1));
        await CaptureBaseline(project);
        var drifted = await ReadPending(project);
        Assert.False(Assert.Single(drifted.FitSummary).StillFits);

        var recheckedResult = CliInProcess.Run(_workerRoot, null, true, "recheck-pending-changes", "--project", project,
            "--expected-revision", drifted.Revision, "--json");
        var rechecked = SuccessfulSnapshot(recheckedResult);
        Assert.Contains(rechecked.Changes, change => change.ChangeId == changeId);
        Assert.True(Assert.Single(rechecked.FitSummary).StillFits);
        Assert.NotEqual(drifted.Revision, rechecked.Revision);

        var removedResult = CliInProcess.Run(_workerRoot, null, true, "remove-pending-change", "--project", project,
            "--expected-revision", rechecked.Revision, "--change-id", changeId, "--json");
        var removed = SuccessfulSnapshot(removedResult);
        Assert.Empty(removed.Changes);
        Assert.NotNull(removed.DraftId);
    }

    [Fact]
    public async Task ExpectedContextArgumentsRefuseStaleReadAndPendingWritesWithoutChangingTheStore()
    {
        using var cache = _pristine.NewScratch();
        var text = SeededProject.SeedText(cache, _pristine.Seed);
        var projectPath = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        await CaptureBaseline(projectPath);
        var project = new ProjectLocator(Path.GetFullPath(projectPath),
            Path.GetFileNameWithoutExtension(projectPath));
        using var database = ProjectMotifDatabase.Open(projectPath);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var baseline = new BaselineRepository(database).GetCurrent(workspaceKey)!.Token;
        var staleBaseline = new BaselineToken(baseline.ProjectIdentity, baseline.SemanticSnapshotDigest,
            baseline.ProjectionVersion, baseline.CapturedUtc, "sha256:" + new string('0', 64),
            baseline.CapturedHostSessionId, baseline.CapturedEditGeneration);
        var staleContext = new ExpectedContext(staleBaseline);
        var contextJson = System.Text.Json.JsonSerializer.Serialize(staleContext, MotifJson.CreateOptions());

        var projection = new BaselineRepository(database).GetCurrentTextWords(workspaceKey, [text.TextId])!;
        var sourceLine = projection.Projection.Texts.Single().Lines.First(line => line.Tokens.Count > 0);
        var sourceToken = sourceLine.Tokens.First(token => token.WordformId is not null);
        var anchor = new OccurrenceAnchor(text.TextId, sourceLine.ParagraphId, sourceLine.SegmentId,
            sourceToken.OccurrenceIndex);
        var readRepository = new ReadStateRepository(database);
        readRepository.Upsert(new ReadOccurrenceRecord(anchor, "{}"));
        var readRowsBefore = readRepository.GetForText(text.TextId);

        var read = CliInProcess.Run(_workerRoot, null, true, "word", "read-state",
            "--project", projectPath, "--text", text.TextId.ToString("D"), "--unread",
            "--expected-context", contextJson, "--json");
        Assert.NotEqual(0, read.ExitCode);
        Assert.Equal("texts.evidence-changed", ProjectionJson.Deserialize<FailureEnvelope>(read.Error)!.Code);
        Assert.Equal(readRowsBefore, readRepository.GetForText(text.TextId));

        var initial = PendingChanges.Put(new PutPendingChangeRequest(projectPath,
            SIL.Motif.Host.MotifProductVersion.CurrentText, "none",
            new ChangeIntent("cli-context-existing", AnalysisChangeKinds.Reject,
                CanonicalId.FromGuid(text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(text.ApprovedAnalysisId).Value))
        {
            ExpectedContext = new ExpectedContext(baseline),
        }, TestActors.Person);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var proposalRepository = new ProposalRepository(database);
        var draftBefore = proposalRepository.GetDraft(PendingChanges.DraftName);
        var fitRowsBefore = ReadPendingFitRows(database);

        var put = CliInProcess.Run(_workerRoot, null, true, "put-pending-change",
            "--project", projectPath, "--expected-revision", initial.Value!.Revision,
            "--change-id", "cli-context-stale", "--kind", AnalysisChangeKinds.Reject,
            "--word", SeededProject.AnalysedWordForm,
            "--wordform-id", CanonicalId.FromGuid(text.AnalysedWordformId).Value,
            "--stored-analysis-id", CanonicalId.FromGuid(text.ApprovedAnalysisId).Value,
            "--expected-context", contextJson, "--json");
        Assert.NotEqual(0, put.ExitCode);
        Assert.Equal("texts.evidence-changed", ProjectionJson.Deserialize<FailureEnvelope>(put.Error)!.Code);
        Assert.Equal(draftBefore, proposalRepository.GetDraft(PendingChanges.DraftName));
        Assert.Equal(fitRowsBefore, ReadPendingFitRows(database));
    }

    [Fact]
    public async Task AStaleRevisionIsRefusedAndARetryLandsOnce()
    {
        var project = _pristine.CopyProjectFile();
        var firstWordform = AddWordform(project, "agent-stale-word-a");
        var secondWordform = AddWordform(project, "agent-stale-word-b");
        await CaptureBaseline(project);
        var initial = await ReadPending(project);
        var firstId = "agent-change-a-" + Guid.NewGuid().ToString("N");
        var secondId = "agent-change-b-" + Guid.NewGuid().ToString("N");

        var first = SuccessfulSnapshot(await Put(project, initial.Revision, firstId,
            "agent-stale-word-a", firstWordform));
        var stale = await Put(project, initial.Revision, secondId, "agent-stale-word-b", secondWordform);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), stale.ExitCode);
        var refusal = ProjectionJson.Deserialize<FailureEnvelope>(stale.Error)!;
        Assert.Equal("change.revision-conflict", refusal.Code);

        var afterRefusal = await ReadPending(project);
        Assert.Equal(first.Revision, afterRefusal.Revision);
        Assert.Single(afterRefusal.Changes);
        Assert.Contains(afterRefusal.Changes, change => change.ChangeId == firstId);

        var retried = SuccessfulSnapshot(await Put(project, afterRefusal.Revision, secondId,
            "agent-stale-word-b", secondWordform));
        Assert.Equal(2, retried.Changes.Count);
        Assert.Single(retried.Changes, change => change.ChangeId == secondId);
    }

    [Fact]
    public async Task ACanonicalWordformIdBeginningWithDashesRemainsAnOptionValue()
    {
        var project = _pristine.CopyProjectFile();
        await CaptureBaseline(project);
        var pending = await ReadPending(project);
        const string wordformId = "--AAAAAAAAAAAAAAAAAAAA";

        var result = CliInProcess.Run(_workerRoot, null, true,
            "put-pending-change", "--project", project, "--expected-revision", pending.Revision,
            "--change-id", "agent-change-dash-id", "--kind", "incorrect-spelling", "--word", "absent",
            "--wordform-id", wordformId, "--json");

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        var refusal = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal("change.wordform-missing", refusal.Code);
        Assert.Equal(wordformId, refusal.Detail!["wordformId"]);
    }

    [Fact]
    public async Task AnEditedSentenceReturnsUncertainEvidenceInJson()
    {
        var scenario = await PrepareUncertainOccurrence();
        EditSentenceWord(scenario.Project, scenario.Text.FirstParagraphId, scenario.Text.FirstSegmentId,
            "changedcliword", "motifanalysed changedcliword.");
        File.SetLastWriteTimeUtc(scenario.Project,
            File.GetLastWriteTimeUtc(scenario.Project).AddMinutes(1));
        await CaptureBaseline(scenario.Project);
        var beforeRecheck = await ReadPending(scenario.Project);

        var response = CliInProcess.Run(_workerRoot, null, true,
            "recheck-pending-changes", "--project", scenario.Project,
            "--expected-revision", beforeRecheck.Revision, "--json");
        var rechecked = SuccessfulSnapshot(response);
        var fit = Assert.Single(rechecked.FitSummary);

        Assert.Equal("uncertain", fit.Status);
        Assert.Equal("changedcliword", Assert.Single(fit.Uncertainty!.AfterTokens,
            token => token.Index == 1).Form);
    }

    [Fact]
    public async Task ReconfirmPendingChangeUpdatesTheFitSummary()
    {
        var scenario = await PrepareUncertainOccurrence();
        EditSentenceWord(scenario.Project, scenario.Text.FirstParagraphId, scenario.Text.FirstSegmentId,
            "changedcliword", "motifanalysed changedcliword.");
        File.SetLastWriteTimeUtc(scenario.Project,
            File.GetLastWriteTimeUtc(scenario.Project).AddMinutes(1));
        await CaptureBaseline(scenario.Project);
        var pending = await ReadPending(scenario.Project);
        var checkedResult = CliInProcess.Run(_workerRoot, null, true,
            "recheck-pending-changes", "--project", scenario.Project,
            "--expected-revision", pending.Revision, "--json");
        var uncertain = SuccessfulSnapshot(checkedResult);
        var change = Assert.Single(uncertain.Changes);

        var result = CliInProcess.Run(_workerRoot, null, true,
            "reconfirm-pending-change", "--project", scenario.Project,
            "--expected-revision", uncertain.Revision, "--change-id", change.ChangeId, "--json");
        var reconfirmed = SuccessfulSnapshot(result);

        Assert.Equal("fits", Assert.Single(reconfirmed.FitSummary).Status);
        Assert.NotEqual(uncertain.Revision, reconfirmed.Revision);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Spell(Guid id, bool canonical) => canonical ? CanonicalId.FromGuid(id).Value : id.ToString("D");

    [Fact]
    public async Task ACanonicalIdIsAcceptedByTheOccurrenceFlagsAndTheTextsFlagButAPrefixedOneIsNot()
    {
        // The occurrence flags: the scenario itself asserts the Pending change fits.
        var scenario = await PrepareUncertainOccurrence(canonicalIds: true);

        var canonicalText = CanonicalId.FromGuid(scenario.Text.TextId).Value;
        var accepted = CliInProcess.Run(_workerRoot, null, true, "selection", "set-default",
            "--project", scenario.Project, "--name", "canonical-texts", "--texts", canonicalText, "--json");
        var prefixed = CliInProcess.Run(_workerRoot, null, true, "selection", "set-default",
            "--project", scenario.Project, "--name", "prefixed-texts", "--texts",
            CanonicalId.FromGuid(scenario.Text.TextId, "op-").Value, "--json");

        // A refused id prints the verb's usage line, which names --texts; an accepted one never reaches it.
        Assert.DoesNotContain("--texts", accepted.Output + accepted.Error, StringComparison.Ordinal);
        Assert.Contains("--texts", prefixed.Output + prefixed.Error, StringComparison.Ordinal);
    }

    private Task CaptureBaseline(string project)
    {
        var result = CliInProcess.Run(_workerRoot, null, false,
            "baseline", "capture", "--project", project, "--json");
        Assert.True(result.ExitCode == 0, result.FailureDetails);
        return Task.CompletedTask;
    }

    private async Task<CliOccurrenceScenario> PrepareUncertainOccurrence(bool canonicalIds = false)
    {
        using var cache = _pristine.NewScratch();
        var text = SeededProject.SeedText(cache, _pristine.Seed);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>()
            .GetObject(text.FirstParagraphId);
        Guid otherWordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var otherWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("cli-second-word", cache.DefaultVernWs));
            otherWordformId = otherWordform.Guid;
            paragraph.SegmentsOS[0].AnalysesRS.Insert(1, otherWordform);
            paragraph.Contents = TsStringUtils.MakeString(
                $"{SeededProject.AnalysedWordForm} cli-second-word{SeededProject.PunctuationForm}",
                cache.DefaultVernWs);
            paragraph.ParseIsCurrent = true;
        });
        var project = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        await CaptureBaseline(project);
        var pending = await ReadPending(project);
        var changeId = "cli-occurrence-" + Guid.NewGuid().ToString("N");
        var added = CliInProcess.Run(_workerRoot, null, true,
            "put-pending-change", "--project", project,
            "--expected-revision", pending.Revision,
            "--change-id", changeId, "--kind", AnalysisChangeKinds.Reject,
            "--word", SeededProject.AnalysedWordForm,
            "--wordform-id", CanonicalId.FromGuid(text.AnalysedWordformId).Value,
            "--stored-analysis-id", CanonicalId.FromGuid(text.ApprovedAnalysisId).Value,
            "--occurrence-text-id", Spell(text.TextId, canonicalIds),
            "--occurrence-paragraph-id", Spell(text.FirstParagraphId, canonicalIds),
            "--occurrence-segment-id", Spell(text.FirstSegmentId, canonicalIds),
            "--occurrence-index", "0", "--json");
        Assert.Equal("fits", Assert.Single(SuccessfulSnapshot(added).FitSummary).Status);
        return new CliOccurrenceScenario(project, text, otherWordformId);
    }

    private static void EditSentenceWord(string project, Guid paragraphId, Guid segmentId,
        string replacementForm, string contents)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(project);
        var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaRepository>().GetObject(paragraphId);
        var segment = cache.ServiceLocator.GetInstance<ISegmentRepository>().GetObject(segmentId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var replacement = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(replacementForm, cache.DefaultVernWs));
            segment.AnalysesRS.RemoveAt(1);
            segment.AnalysesRS.Insert(1, replacement);
            paragraph.Contents = TsStringUtils.MakeString(contents, cache.DefaultVernWs);
            paragraph.ParseIsCurrent = true;
        });
        new FwDataProjectLoader().SavePrivate(cache);
    }

    private Task<PendingChangesSnapshot> ReadPending(string project)
    {
        var result = CliInProcess.Run(_workerRoot, null, true,
            "pending-changes", "--project", project, "--json");
        return Task.FromResult(SuccessfulSnapshot(result));
    }

    private Task<CliProcessResult> Put(string project, string revision, string changeId, string word, string wordformId) =>
        Task.FromResult(CliInProcess.Run(_workerRoot, null, true,
            "put-pending-change", "--project", project, "--expected-revision", revision,
            "--change-id", changeId, "--kind", "incorrect-spelling", "--word", word,
            "--wordform-id", wordformId, "--json"));

    private static PendingChangesSnapshot SuccessfulSnapshot(CliProcessResult result)
    {
        Assert.True(result.ExitCode == 0, result.FailureDetails);
        return ProjectionJson.Deserialize<PendingChangesSnapshot>(result.Output)!;
    }

    private static IReadOnlyList<string> ReadPendingFitRows(MotifDatabase database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DraftRevision, ProjectLastWriteUtcTicks, BaselineIdentity, FitSummaryJson
            FROM PendingChangeFits ORDER BY DraftRevision, ProjectLastWriteUtcTicks, BaselineIdentity;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join("\u001f", reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3)));
        return rows;
    }

    private static void RecordParseAssessment(string path, string word, Guid formId, Guid msaId)
    {
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        using var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        var selection = Selection.Create("CLI acceptance", [word]);
        var reading = new ParseAnalysis([new ParseMorph(formId.ToString("D"), msaId.ToString("D"), null, null)]);
        var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, word, 0, false, false,
            false, [reading], []);
        var assessedWord = new AssessedWord(word, "analysed",
            [new ParsedAnalysis(null, [], 0, "sha256:cli-reading")]) { Morphology = morphology };
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: "cli-accept-assessment",
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: AssessmentKind.Coverage.ToStoredKind(),
            ScopeJson: "{}",
            ScopeDigest: "sha256:cli-scope",
            Subject: new AssessmentSubject.Words(selection, "whitespace-and-punctuation", "1"),
            BaselineToken: JsonSerializer.Serialize(baseline.Token),
            OutcomeDigest: "sha256:cli-outcome",
            SemanticDigest: "sha256:cli-semantic",
            GrammarSourceSha256: "sha256:cli-grammar",
            ModelFingerprint: "cli-test",
            Pipeline: "cli-test",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([assessedWord]),
            SavedUtc: "2026-09-28T12:00:00Z"
        ));
    }

    private static string AddWordform(string project, string word)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(project);
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid);
        new FwDataProjectLoader().SavePrivate(cache);
        return SIL.Motif.Contract.Ids.CanonicalId.FromGuid(wordformId).Value;
    }

    private sealed record CliOccurrenceScenario(string Project, SIL.Motif.Tests.TestFixtures.SeededText Text,
        Guid OtherWordformId);

}
