using SIL.Motif.Host;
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
    private readonly string _root = MachineScope.UniqueScratch("motif-agent-changes-");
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
    public async Task AStoredChangeIsListedAndRemovedAtTheCurrentRevisionOnly()
    {
        var project = _pristine.CopyProjectFile();
        var wordform = AddWordform(project, "agent-roundtrip-word");
        await CaptureBaseline(project);
        var initial = await ReadPending(project);
        Assert.Equal("none", initial.Revision);
        Assert.Empty(initial.Changes);
        var changeId = "agent-change-" + Guid.NewGuid().ToString("N");
        var staged = PendingChanges.Put(new PutPendingChangeRequest(project,
            SIL.Motif.Host.MotifProductVersion.CurrentText, initial.Revision,
            new ChangeIntent(changeId, "incorrect-spelling", wordform, "agent-roundtrip-word")), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        var listed = await ReadPending(project);
        Assert.Contains(listed.Changes, change => change.ChangeId == changeId);

        var stale = CliInProcess.Run(_workerRoot, null, true, "remove-pending-change", "--project", project,
            "--expected-revision", initial.Revision, "--change-id", changeId, "--json");
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), stale.ExitCode);
        Assert.Equal("change.revision-conflict", ProjectionJson.Deserialize<FailureEnvelope>(stale.Error)!.Code);

        var removedResult = CliInProcess.Run(_workerRoot, null, true, "remove-pending-change", "--project", project,
            "--expected-revision", listed.Revision, "--change-id", changeId, "--json");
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

        var put = PendingChanges.Put(new PutPendingChangeRequest(projectPath,
            SIL.Motif.Host.MotifProductVersion.CurrentText, initial.Value!.Revision,
            new ChangeIntent("cli-context-stale", AnalysisChangeKinds.Reject,
                CanonicalId.FromGuid(text.AnalysedWordformId).Value, SeededProject.AnalysedWordForm,
                StoredAnalysisId: CanonicalId.FromGuid(text.ApprovedAnalysisId).Value))
        {
            ExpectedContext = staleContext,
        }, TestActors.Person);
        Assert.Equal("texts.evidence-changed", put.Refusal?.Code);
        Assert.Equal(draftBefore, proposalRepository.GetDraft(PendingChanges.DraftName));
        Assert.Equal(fitRowsBefore, ReadPendingFitRows(database));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ACanonicalWordformIdBeginningWithDashesRemainsAnOptionValue()
    {
        var project = _pristine.CopyProjectFile();
        await CaptureBaseline(project);
        var pending = await ReadPending(project);
        const string wordformId = "--AAAAAAAAAAAAAAAAAAAA";

        var result = CliInProcess.Run(_workerRoot, null, true,
            "remove-analysis", "--project", project, "--expected-revision", pending.Revision,
            "--change-id", "agent-change-dash-id", "--word", "absent", "--wordform-id", wordformId,
            "--analysis-id", CanonicalId.Mint().Value, "--json");

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        var refusal = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal("change.wordform-missing", refusal.Code);
        Assert.Equal(wordformId, refusal.Detail!["wordformId"]);
    }

    [Fact]
    public async Task ACanonicalIdIsAcceptedByTheTextsFlagButAPrefixedOneIsNot()
    {
        using var cache = _pristine.NewScratch();
        var text = SeededProject.SeedText(cache, _pristine.Seed);
        var project = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        await CaptureBaseline(project);

        var accepted = CliInProcess.Run(_workerRoot, null, true, "selection", "set-default",
            "--project", project, "--name", "canonical-texts", "--texts",
            CanonicalId.FromGuid(text.TextId).Value, "--json");
        var prefixed = CliInProcess.Run(_workerRoot, null, true, "selection", "set-default",
            "--project", project, "--name", "prefixed-texts", "--texts",
            CanonicalId.FromGuid(text.TextId, "op-").Value, "--json");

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

    private Task<PendingChangesSnapshot> ReadPending(string project)
    {
        var result = CliInProcess.Run(_workerRoot, null, true,
            "pending-changes", "--project", project, "--json");
        return Task.FromResult(SuccessfulSnapshot(result));
    }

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

}
