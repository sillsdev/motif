using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed partial class ApplyProposalTests
{
    [Fact]
    public async Task MsPerWordDividesTheAfterParseByTheWordsParsedNotTheWordsCompared()
    {
        var (path, pending) = await TriedPendingChange("progress-ms-per-word");
        SetReportNumbers(path, ratio: 1.25, wordsAtLimit: 0, wordsCompared: 4);
        SetTrialParse(path, parseAfterSeconds: 2, reusedWords: 0, parsedWords: 8);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        Assert.Equal(250, Assert.Single(ProgressRows(path)).Row.MsPerWord);
    }

    [Fact]
    public async Task MsPerWordLeavesReusedWordsOutAndStoresHowManyThereWere()
    {
        var (path, pending) = await TriedPendingChange("progress-reuse");
        SetTrialParse(path, parseAfterSeconds: 2, reusedWords: 3, parsedWords: 1);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Equal((2000d, 1, 3), (row.MsPerWord, row.WordsParsed, row.WordsReused));
    }

    [Fact]
    public async Task MsPerWordIsUnavailableWhenEveryWordWasReused()
    {
        var (path, pending) = await TriedPendingChange("progress-all-reused");
        SetTrialParse(path, parseAfterSeconds: 0.004, reusedWords: 4, parsedWords: 0);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Null(row.MsPerWord);
        Assert.Contains("msPerWord", row.Unavailable![ProgressUnavailable.ReusedParses]);
    }

    [Fact]
    public async Task ATrialOfAnotherRevisionGivesNoParseFigures()
    {
        var (path, pending) = await TriedPendingChange("progress-old-revision");
        SetReportNumbers(path, ratio: 1.25, wordsAtLimit: 0, wordsCompared: 4);
        SetTrialParse(path, parseAfterSeconds: 2, reusedWords: 0, parsedWords: 8);
        using var database = ProjectMotifDatabase.Open(path);
        var id = CanonicalId.Parse(pending.DraftId!);

        var row = ProgressEventFacts.ForClosing(database, database.Project, id, ProgressOutcome.Discarded, 1,
            "sha256:a-later-revision");

        Assert.Null(row.MsPerWord);
        Assert.Null(row.ParserWorkRatio);
        Assert.Null(row.WordsAtWorkCap);
        Assert.Contains("parserWorkRatio", row.Unavailable![ProgressUnavailable.NoTrialOfRevision]);
        Assert.Equal(1, row.TrialsAtLeast);
    }

    [Fact]
    public async Task AnAlreadyAppliedReceiptHasNoDeltaBecauseNothingChangedNotBecauseAReadFailed()
    {
        var (path, pending) = await TriedPendingChange("progress-already-applied");
        using var database = ProjectMotifDatabase.Open(path);

        var row = ProgressEventFacts.ForApply(database, database.Project, CanonicalId.Parse(pending.DraftId!), 1,
            before: null, after: new ProgressGrammarCounts(2, 0, 0, 2), gateJobId: null, revision: null,
            alreadyApplied: true);

        Assert.Null(row.Delta);
        Assert.Equal(["delta"], row.Unavailable![ProgressUnavailable.AlreadyApplied]);
        Assert.Equal(2, row.LexicalEntries);
    }

    [Fact]
    public async Task ADiscardWhoseProgressEventCannotBeWrittenSaysSoInTheProjectLog()
    {
        var (path, pending) = await TriedPendingChange("progress-discard-fault");
        Assert.True(PendingChanges.Remove(new RemovePendingChangeRequest(path, ProductVersion, pending.Revision,
            pending.Changes.Single().ChangeId), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(path, ProductVersion, "dropped", null), TestActors.Person).Succeeded);
        ProgressEventStore.FaultForTest.Value = () => throw new InvalidOperationException("Injected.");
        try
        {
            var discarded = ProposalCommands.DiscardDraft(new(path, ProductVersion, "dropped"), TestActors.Person);
            Assert.True(discarded.Succeeded, discarded.Refusal?.Message);
        }
        finally { ProgressEventStore.FaultForTest.Value = null; }

        var log = ProjectDiagnosticLog.PathFor(path);
        Assert.True(File.Exists(log));
        Assert.Contains("progress event could not be written", File.ReadAllText(log), StringComparison.Ordinal);
    }

    // Rewrites what the Trial job recorded about its after-side parse.
    private static void SetTrialParse(string path, double parseAfterSeconds, int reusedWords, int parsedWords)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT JobId, ResultJson FROM Jobs WHERE Kind = 'trial';";
        string jobId;
        JsonNode result;
        using (var reader = read.ExecuteReader())
        {
            Assert.True(reader.Read());
            jobId = reader.GetString(0);
            result = JsonNode.Parse(reader.GetString(1))!;
        }
        var phase = result["phases"]!.AsArray().Single(item => (string?)item!["name"] == "parse-after")!;
        phase["seconds"] = parseAfterSeconds;
        result["reviewAfterReuse"] = new JsonObject { ["reusedWords"] = reusedWords, ["parsedWords"] = parsedWords };
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE Jobs SET ResultJson = $json WHERE JobId = $id;";
        write.Parameters.AddWithValue("$json", result.ToJsonString());
        write.Parameters.AddWithValue("$id", jobId);
        Assert.Equal(1, write.ExecuteNonQuery());
    }
}
