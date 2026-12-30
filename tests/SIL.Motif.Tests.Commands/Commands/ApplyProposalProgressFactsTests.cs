using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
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

    [Fact]
    public async Task ARequeuedTrialCountsItsCommandPhasesOnce()
    {
        var (path, pending) = await TriedPendingChange("progress-requeued");
        using var database = ProjectMotifDatabase.Open(path);
        var first = SetTrialSpan(database, "10:00:00", "10:01:00", cliSeconds: 120, slotWaitSeconds: 5);
        var jobs = new JobRepository(database);
        var again = jobs.Retry(first, jobs.Get(first)!.Version);
        CompleteAs(database, again.JobId, first, "11:00:00", "11:00:30");

        var row = ProgressEventFacts.ForClosing(database, database.Project, CanonicalId.Parse(pending.DraftId!),
            ProgressOutcome.Discarded, 1, revision: null);

        // 125 s of command phases once, then 60 s and 30 s of the two attempts, each with 3 s after completion.
        Assert.Equal(221, row.TrialSecondsAtLeast);
        Assert.Equal(2, row.TrialsAtLeast);
    }

    [Fact]
    public async Task TrialsThatRanAtTheSameTimeCountEachMomentOnce()
    {
        var (path, pending) = await TriedPendingChange("progress-overlap");
        using var database = ProjectMotifDatabase.Open(path);
        var first = SetTrialSpan(database, "10:00:00", "10:01:40", cliSeconds: 0, slotWaitSeconds: 0);
        var jobs = new JobRepository(database);
        var second = jobs.Retry(first, jobs.Get(first)!.Version);
        CompleteAs(database, second.JobId, first, "10:00:10", "10:03:00", ownLineage: true);

        var row = ProgressEventFacts.ForClosing(database, database.Project, CanonicalId.Parse(pending.DraftId!),
            ProgressOutcome.Discarded, 1, revision: null);

        Assert.Equal(183, row.TrialSecondsAtLeast);
    }

    [Fact]
    public async Task DiscardingATriedDraftTakesTheFiguresFromItsTrial()
    {
        var (path, pending) = await TriedPendingChange("progress-discard-figures");
        SetReportNumbers(path, ratio: 1.25, wordsAtLimit: 2, wordsCompared: 4);
        SetTrialParse(path, parseAfterSeconds: 2, reusedWords: 0, parsedWords: 8);
        string draftName;
        using (var database = ProjectMotifDatabase.Open(path))
            draftName = new ProposalRepository(database).Get(CanonicalId.Parse(pending.DraftId!)).DraftName!;

        var discarded = ProposalCommands.DiscardDraft(new(path, ProductVersion, draftName, InputTokens: 1200,
            OutputTokens: -1), TestActors.Person);
        Assert.True(discarded.Succeeded, discarded.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Equal((250d, 1.25, 2), (row.MsPerWord, row.ParserWorkRatio, row.WordsAtWorkCap));
        Assert.Equal(1200, row.InputTokens);
        Assert.Null(row.OutputTokens);
        Assert.Contains("outputTokens", row.Unavailable![ProgressUnavailable.OutOfRange]);
    }

    [Fact]
    public async Task ApplyKeepsTheTokenCountsTheCallerPassed()
    {
        var (path, pending) = await TriedPendingChange("progress-tokens");

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, pending.DraftId!, pending.Revision,
            TestActors.Person, InputTokens: 5000, OutputTokens: 700), parserPath: template.ParserPath);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, bytes) = Assert.Single(ProgressRows(path));
        Assert.Equal((5000L, 700L), (row.InputTokens, row.OutputTokens));
        Assert.True(bytes < 1024, bytes.ToString());
    }

    [Fact]
    public async Task ATrialThatHasNotCompletedSaysSoRatherThanNotRecorded()
    {
        var (path, pending) = await TriedPendingChange("progress-uncompleted");
        using var database = ProjectMotifDatabase.Open(path);
        Execute(database, "UPDATE Jobs SET Status = 'running', ArchivedUtc = NULL, ResultJson = NULL " +
            "WHERE Kind = 'trial';");

        var row = ProgressEventFacts.ForClosing(database, database.Project, CanonicalId.Parse(pending.DraftId!),
            ProgressOutcome.Discarded, 1, "sha256:any");

        Assert.Contains("trialSecondsAtLeast", row.Unavailable![ProgressUnavailable.NoCompletedTrial]);
        Assert.Contains("msPerWord", row.Unavailable![ProgressUnavailable.NoCompletedTrial]);
    }

    [Fact]
    public async Task AWordListTrialOfTheRevisionIsNamedAsSuch()
    {
        var (path, pending) = await TriedPendingChange("progress-word-list");
        using var database = ProjectMotifDatabase.Open(path);
        Execute(database, "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.sample', 'working-set') " +
            "WHERE JobId IN (SELECT JobId FROM Jobs WHERE Kind = 'trial');");
        var id = CanonicalId.Parse(pending.DraftId!);
        var revision = ProgressEventFacts.RevisionOf(() => new ProposalRepository(database).Get(id));

        var row = ProgressEventFacts.ForClosing(database, database.Project, id, ProgressOutcome.Discarded, 1, revision);

        Assert.Contains("msPerWord", row.Unavailable![ProgressUnavailable.WordListTrialOnly]);
    }

    [Fact]
    public async Task ATrialWithNoWordToParseSaysSo()
    {
        var (path, pending) = await TriedPendingChange("progress-no-words");
        SetTrialParse(path, parseAfterSeconds: 0.004, reusedWords: 0, parsedWords: 0);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Contains("msPerWord", row.Unavailable![ProgressUnavailable.NothingToParse]);
    }

    private static void Execute(MotifDatabase database, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        Assert.True(command.ExecuteNonQuery() > 0, sql);
    }

    // Fixed times and command phases; 3 s of cleanup and publishing follow completion.
    private static string SetTrialSpan(MotifDatabase database, string created, string updated, double cliSeconds,
        double slotWaitSeconds)
    {
        var listing = new JobRepository(database);
        string jobId, result;
        using (var connection = database.OpenConnection())
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT JobId, ResultJson FROM Jobs WHERE Kind = 'trial';";
            using var reader = read.ExecuteReader();
            Assert.True(reader.Read());
            (jobId, result) = (reader.GetString(0), reader.GetString(1));
        }
        var node = JsonNode.Parse(result)!;
        node["phases"] = new JsonArray(
            Phase("cli-prequeue", cliSeconds), Phase("cleanup", 1), Phase("report-publish", 2));
        Execute(database, "UPDATE Jobs SET ResultJson = $json, CreatedUtc = $created, UpdatedUtc = $updated WHERE JobId = $id;",
            ("$json", node.ToJsonString()), ("$created", At(created)), ("$updated", At(updated)), ("$id", jobId));
        Execute(database, "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.cliPhases', json($phases)) " +
            "WHERE JobId = $id;", ("$id", jobId),
            ("$phases", new JsonArray(Phase("parser-slot-wait", slotWaitSeconds)).ToJsonString()));
        return jobId;
    }

    private static void CompleteAs(MotifDatabase database, string jobId, string like, string created, string updated,
        bool ownLineage = false) =>
        Execute(database, "UPDATE Jobs SET Status = 'completed', CreatedUtc = $created, UpdatedUtc = $updated, ArchivedUtc = $updated, " +
            "ResultJson = (SELECT ResultJson FROM Jobs WHERE JobId = $like)" +
            (ownLineage ? ", LineageId = JobId, Attempt = 1" : "") + " WHERE JobId = $id;",
            ("$created", At(created)), ("$updated", At(updated)), ("$like", like), ("$id", jobId));

    private static string At(string time) => $"2026-01-05T{time}.0000000Z";

    private static JsonObject Phase(string name, double seconds) => new() { ["name"] = name, ["seconds"] = seconds };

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
