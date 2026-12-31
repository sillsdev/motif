using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Projection.Store;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli;

/// <summary>Apply, discard, withdraw and undo each leave one progress event that holds nothing authored.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class ProgressEventRecordingTests(PristineProjectFixture pristine, ITestOutputHelper output)
    : ApplyPromotionGatingFixtureBase(pristine)
{
    private List<ProgressEvent> Events()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EventJson FROM ProgressEvents ORDER BY EventId;";
        using var reader = command.ExecuteReader();
        var events = new List<ProgressEvent>();
        while (reader.Read())
        {
            var json = reader.GetString(0);
            output.WriteLine($"{json.Length}: {json}");
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) < 2048, json);
            events.Add(JsonSerializer.Deserialize<ProgressEvent>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        }
        return events;
    }

    [Fact]
    public void ApplyThenUndoRecordsTheAddedEntryAndTakesItBack()
    {
        var proposalId = FinalizeAndTrial("progress-entry", draft =>
        {
            var composed = ProposalCommands.ComposeIntent(new(_fwDataPath, ProductVersion, draft,
                "compose-author-lexical-entry", JsonSerializer.Serialize(new
                {
                    form = "tuig", formWs = NewLangProjFixture.VernacularTag,
                    morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                    gloss = "year", analysisWs = NewLangProjFixture.AnalysisTag,
                    msa = new { kind = "stem", category = CanonicalId.FromGuid(_seed.PartOfSpeechId).Value },
                })), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
        });
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));
        Assert.True(restored.Succeeded, restored.Refusal?.Message);

        var events = Events();
        Assert.Equal([ManifestStatus.Applied, ProgressOutcome.Reverted], events.Select(e => e.Outcome));
        var (apply, undo) = (events[0], events[1]);
        Assert.Equal((1, 0, 0, 1), (apply.Delta!.Entries, apply.Delta.PhonRules, apply.Delta.MorphRules, apply.Delta.Allomorphs));
        Assert.Equal((-1, 0, 0, -1), (undo.Delta!.Entries, undo.Delta.PhonRules, undo.Delta.MorphRules, undo.Delta.Allomorphs));
        Assert.Equal(apply.LexicalEntries - 1, undo.LexicalEntries);
        Assert.Equal((apply.ProposalNumber, proposalId, proposalId), (undo.ProposalNumber, undo.ProposalId, undo.BacktrackOf));
        Assert.Null(undo.WallSecondsAtLeast);
        Assert.Contains("wallSecondsAtLeast", undo.Unavailable![ProgressUnavailable.NotAnApply]);
    }

    [Fact]
    public void DiscardAndWithdrawEachRecordOneEventAndARefusedOneRecordsNone()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var sense = CanonicalId.FromGuid(_seed.FirstSenseId).Value;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "dropped", null),
            TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, "dropped", sense,
            NewLangProjFixture.AnalysisTag, "secret words"), TestActors.Person).Succeeded);
        var discarded = ProposalCommands.DiscardDraft(
            new DiscardDraftRequest(_fwDataPath, ProductVersion, "dropped"), TestActors.Person);
        Assert.True(discarded.Succeeded, discarded.Refusal?.Message);
        Assert.False(ProposalCommands.DiscardDraft(
            new DiscardDraftRequest(_fwDataPath, ProductVersion, "dropped"), TestActors.Person).Succeeded);
        var proposalId = FinalizeAndTrial("taken-back", "taken back gloss");
        var request = new RejectRequest(_fwDataPath, ProductVersion, proposalId);
        var withdrawn = ProposalCommands.Withdraw(request, TestActors.Person);
        Assert.True(withdrawn.Succeeded, withdrawn.Refusal?.Message);
        Assert.False(ProposalCommands.Withdraw(request, TestActors.Person).Succeeded);

        var events = Events();
        Assert.Equal([ProgressOutcome.Discarded, ManifestStatus.Withdrawn], events.Select(e => e.Outcome));
        Assert.Equal([1, 2], events.Select(e => e.ProposalNumber));
        Assert.Equal(1, events[0].OperationCount);
        Assert.Equal(proposalId, events[1].ProposalId);
        Assert.Equal(2, events[1].OperationCount);
        // Neither Proposal had a Trial the store holds, which is not the same as none having run.
        Assert.All(events, e =>
        {
            Assert.Null(e.TrialsAtLeast);
            Assert.Contains("trialsAtLeast", e.Unavailable![ProgressUnavailable.NoTrialHeld]);
        });
        Assert.DoesNotContain("secret words", JsonSerializer.Serialize(events), StringComparison.Ordinal);
        Assert.Contains("applySeconds", events[0].Unavailable![ProgressUnavailable.NotAnApply]);
        Assert.Contains("lexicalEntries", events[0].Unavailable![ProgressUnavailable.ProjectNotOpen]);
    }

    [Fact]
    public void RejectAndSupersedeEachRecordOneEvent()
    {
        var declined = FinalizeAndTrial("declined", "declined gloss");
        var replaced = FinalizeAndTrial("replaced", "replaced gloss");
        var replacement = FinalizeAndTrial("replacement", "replacement gloss");

        var rejected = ProposalCommands.Reject(new RejectRequest(_fwDataPath, ProductVersion, declined), TestActors.Person);
        Assert.True(rejected.Succeeded, rejected.Refusal?.Message);
        var superseded = ProposalCommands.Supersede(
            new SupersedeRequest(_fwDataPath, ProductVersion, replaced, replacement), TestActors.Person);
        Assert.True(superseded.Succeeded, superseded.Refusal?.Message);

        var events = Events();
        Assert.Equal([ManifestStatus.Rejected, ManifestStatus.Superseded], events.Select(e => e.Outcome));
        Assert.Equal([declined, replaced], events.Select(e => e.ProposalId));
        Assert.All(events, e => Assert.Equal(2, e.OperationCount));
    }

    [Fact]
    public void AnUndoWhoseApplyCannotBeReadSaysTheReadFailed()
    {
        var proposalId = FinalizeAndTrial("unreadable", "unreadable gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE ProgressEvents SET EventJson = '{' WHERE Outcome = 'applied';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(_fwDataPath));
        Assert.True(restored.Succeeded, restored.Refusal?.Message);

        using var reopened = ProjectMotifDatabase.Open(_fwDataPath);
        using var read = reopened.OpenConnection();
        using var last = read.CreateCommand();
        last.CommandText = "SELECT EventJson FROM ProgressEvents WHERE Outcome = 'reverted';";
        var undo = JsonSerializer.Deserialize<ProgressEvent>((string)last.ExecuteScalar()!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Contains("lexicalEntries", undo.Unavailable![ProgressUnavailable.ReadFailed]);
    }

    // Events with fixed times, so a read since a date or a Proposal has a known answer.
    private void Record(params (string ProposalId, int Day)[] events)
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var (proposalId, day) in events)
            ProgressEventStore.TryAppend(connection, transaction,
                new ProgressEvent { ProposalId = proposalId, Outcome = ProgressOutcome.Discarded },
                new DateTimeOffset(2026, 3, day, 9, 0, 0, TimeSpan.Zero), exception => Assert.Fail(exception.ToString()));
        transaction.Commit();
    }

    private CommandOutcome<GrammarProgressResponse> Since(string since, int? limit = null, string? cursor = null) =>
        GrammarProgressCommand.Run(new GrammarProgressRequest(_fwDataPath, limit, cursor, Since: since),
            TestActors.Person);

    [Fact]
    public void ProgressSinceADateOrAProposalListsTheEventsFromThereInPages()
    {
        var (early, middle, late) = (CanonicalId.Mint("proposal/").Value, CanonicalId.Mint("proposal/").Value,
            CanonicalId.Mint("proposal/").Value);
        Record((early, 1), (middle, 2), (late, 3), (early, 4));

        var byDate = Since("2026-03-02").Value!;
        var byTime = Since("2026-03-03T09:00:00Z").Value!;
        var byProposal = Since(middle).Value!;
        var page = Since("2026-01-01", limit: 3).Value!;
        var rest = Since("2026-01-01", limit: 3, cursor: page.NextCursor).Value!;

        Assert.Equal([middle, late, early], byDate.Events!.Select(e => e.ProposalId));
        Assert.Empty(byDate.Measures);
        Assert.Equal([late, early], byTime.Events!.Select(e => e.ProposalId));
        Assert.Equal([middle, late, early], byProposal.Events!.Select(e => e.ProposalId));
        Assert.Equal((3, 4), (page.Events!.Count, page.EventsTotal));
        Assert.Equal([early], rest.Events!.Select(e => e.ProposalId));
        Assert.Null(rest.NextCursor);
    }

    [Fact]
    public void ProgressSinceRefusesWhatItCannotReadFromAndSaysSo()
    {
        Record((CanonicalId.Mint("proposal/").Value, 1));

        Assert.Equal(RefusalCodes.ProgressSinceInvalid, Since("last week").Refusal!.Code);
        Assert.Equal(RefusalCodes.ProgressSinceNotRecorded, Since(CanonicalId.Mint("proposal/").Value).Refusal!.Code);
        Assert.Empty(Since("2027-01-01").Value!.Events!);
    }

    [Fact]
    public async Task TheCommandLineReadsEventsSinceADateAndKeepsTheTokensADiscardPasses()
    {
        Record();
        Assert.True(ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "spent", null),
            TestActors.Person).Succeeded);
        var scratch = MachineScope.UniqueScratch("motif-progress-since-argv-");
        Directory.CreateDirectory(scratch);

        var discarded = await CliInProcess.RunAsync(scratch, null, false, "discard-draft", "--project", _fwDataPath,
            "--draft", "spent", "--input-tokens", "41", "--output-tokens", "7");
        Assert.True(discarded.ExitCode == 0, discarded.Error);
        var read = await CliInProcess.RunAsync(scratch, null, false, "grammar", "progress", "--project", _fwDataPath,
            "--since", "2026-01-01", "--json");
        Assert.True(read.ExitCode == 0, read.Error);
        var text = await CliInProcess.RunAsync(scratch, null, false, "grammar", "progress", "--project", _fwDataPath,
            "--since", "2026-01-01");

        output.WriteLine(read.Output);
        output.WriteLine(text.Output);
        using var document = JsonDocument.Parse(read.Output);
        var row = document.RootElement.GetProperty("events")[0];
        Assert.Equal((41, 7), (row.GetProperty("inputTokens").GetInt64(), row.GetProperty("outputTokens").GetInt64()));
        Assert.Contains("discarded", text.Output, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(read.Output) <= 8 * 1024, read.Output);
    }

    [Fact]
    public void AnUndoNeverTakesItsCountsFromAnApplyThatWasAlreadyUndone()
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var outcome in new[] { ManifestStatus.Applied, ProgressOutcome.Reverted })
            ProgressEventStore.TryAppend(connection, transaction,
                new ProgressEvent { ProposalId = "p", Outcome = outcome }, DateTimeOffset.UtcNow);

        Assert.Null(ProgressEventStore.LastApplied(connection, transaction, "p"));
    }
}
