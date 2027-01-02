using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Projection.Store;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed partial class ApplyProposalTests
{
    private static List<(ProgressEvent Row, int Bytes)> ProgressRows(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EventJson FROM ProgressEvents ORDER BY EventId;";
        using var reader = command.ExecuteReader();
        var rows = new List<(ProgressEvent, int)>();
        while (reader.Read())
        {
            var json = reader.GetString(0);
            rows.Add((JsonSerializer.Deserialize<ProgressEvent>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
                Encoding.UTF8.GetByteCount(json)));
        }
        return rows;
    }

    private CommandOutcome<ApplyPendingResult> ApplyTried(string path, PendingChangesSnapshot pending) => PendingChangesWorkflow.Apply(
        new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: template.ParserPath);

    [Fact]
    public async Task ApplyRecordsOneSmallProgressEventFromWhatItAlreadyHolds()
    {
        var (path, pending) = await TriedPendingChange("progress-apply");

        var applied = await Wait.Bound(Task.Run(() => ApplyTried(path, pending)), "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var again = ProposalCommands.Apply(new ApplyRequest(path, ProductVersion, pending.DraftId!, TestActors.Person));
        Assert.True(again.Succeeded, again.Refusal?.Message);

        var (row, bytes) = Assert.Single(ProgressRows(path));
        var stages = applied.Value!.Timings!.Stages;
        output.WriteLine($"progress-event {JsonSerializer.Serialize(stages["progress-event"])}; " +
            $"receipt-write {JsonSerializer.Serialize(stages["receipt-write"])}");
        output.WriteLine($"row bytes {bytes}: {JsonSerializer.Serialize(row)}");
        Assert.True(bytes < 2048, bytes.ToString());
        Assert.Equal((1, pending.DraftId, ManifestStatus.Applied), (row.ProposalNumber, row.ProposalId, row.Outcome));
        Assert.Equal(1, applied.Value!.Timings!.ProjectLoads);
        Assert.Equal(1, row.OperationCount);
        Assert.Equal(1, row.TrialsAtLeast);
        Assert.Equal((0, 0, 0, 0, 0), (row.Delta!.Entries, row.Delta.PhonRules, row.Delta.MorphRules, row.Delta.Allomorphs, row.Delta.AdHocRules));
        Assert.NotNull(row.LexicalEntries);
        Assert.NotNull(row.ApplySeconds);
        Assert.NotNull(row.TrialSecondsAtLeast);
        // Each figure is rounded to hundredths by itself, so the sum may differ by a hundredth or two.
        Assert.Equal(row.ApplySeconds!.Value + row.TrialSecondsAtLeast!.Value, row.WallSecondsAtLeast!.Value, tolerance: 0.02);
        Assert.Null(row.TokenCoverage);
        Assert.Contains("tokenCoverage", row.Unavailable![ProgressUnavailable.NoWordList]);
        Assert.Contains("inputTokens", row.Unavailable[ProgressUnavailable.NotSupplied]);
    }

    [Fact]
    public async Task AProgressEventThatCannotBeWrittenNeverFailsTheApply()
    {
        var (path, pending) = await TriedPendingChange("progress-fault");
        ProgressEventStore.FaultForTest.Value = () => throw new InvalidOperationException("Injected.");
        try
        {
            var applied = ApplyTried(path, pending);
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied);
        }
        finally { ProgressEventStore.FaultForTest.Value = null; }

        Assert.Empty(ProgressRows(path));
        using var database = ProjectMotifDatabase.Open(path);
        var record = new ProposalRepository(database).Get(SIL.Motif.Contract.Ids.CanonicalId.Parse(pending.DraftId!));
        Assert.Equal("applied", record.Status);
    }

    [Fact]
    public async Task ApplyTakesTheParseCostFromTheTrialsReport()
    {
        var (path, pending) = await TriedPendingChange("progress-parse-cost");
        SetReportNumbers(path, ratio: 1.25, wordsAtLimit: 2, wordsCompared: 4);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Equal((1.25, 2), (row.ParserWorkRatio, row.WordsAtWorkCap));
        Assert.NotNull(row.WordsReused);
    }

    [Fact]
    public async Task ApplyTakesWordsGainedAndLostFromTheTrialsReport()
    {
        var (path, pending) = await TriedPendingChange("progress-words-gained");
        SetReportGains(path, attestedGained: 3, generatedGained: 2, newNoParseWords: 1);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Equal((5, 1), (row.WordsGained, row.WordsLost));
    }

    [Fact]
    public async Task ApplyLeavesWordsGainedAndLostUnavailableWhenTheReportLacksThem()
    {
        var (path, pending) = await TriedPendingChange("progress-words-gained-missing");
        SetReportGains(path, attestedGained: null, generatedGained: null, newNoParseWords: null);

        var applied = ApplyTried(path, pending);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var (row, _) = Assert.Single(ProgressRows(path));
        Assert.Null(row.WordsGained);
        Assert.Null(row.WordsLost);
        Assert.Contains("wordsGained", row.Unavailable![ProgressUnavailable.NotInTrial]);
        Assert.Contains("wordsLost", row.Unavailable[ProgressUnavailable.NotInTrial]);
    }

    private static void SetReportGains(string path, int? attestedGained, int? generatedGained, int? newNoParseWords)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT ReportId, SummaryJson FROM ReviewReports;";
        string id;
        JsonNode view;
        using (var reader = read.ExecuteReader())
        {
            Assert.True(reader.Read());
            id = reader.GetString(0);
            view = JsonNode.Parse(reader.GetString(1))!;
        }
        var summary = view["summary"]!.AsObject();
        if (attestedGained is { } attested && generatedGained is { } generated)
        {
            var gains = summary["gains"]?.AsObject() ?? new JsonObject();
            gains["attestedGained"] = attested;
            gains["generatedGained"] = generated;
            summary["gains"] = gains;
        }
        else
        {
            summary.Remove("gains");
        }
        summary["wordforms"]!["newNoParseWords"] = newNoParseWords is { } lost ? JsonValue.Create(lost) : null;
        var json = view.ToJsonString();
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE ReviewReports SET SummaryJson = $json, SummaryDigest = $hash WHERE ReportId = $id;";
        write.Parameters.AddWithValue("$json", json);
        write.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        write.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, write.ExecuteNonQuery());
    }

    private static void SetReportNumbers(string path, double ratio, int wordsAtLimit, int wordsCompared)
    {
        using var database = ProjectMotifDatabase.Open(path);
        using var connection = database.OpenConnection();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT ReportId, SummaryJson FROM ReviewReports;";
        string id;
        JsonNode view;
        using (var reader = read.ExecuteReader())
        {
            Assert.True(reader.Read());
            id = reader.GetString(0);
            view = JsonNode.Parse(reader.GetString(1))!;
        }
        var summary = view["summary"]!;
        Assert.NotNull(summary["parserWork"]);
        summary["parserWork"]!["ratio"] = ratio;
        summary["parserWork"]!["wordsCompared"] = wordsCompared;
        // The stand-in parser records no work limit, so its report has no cost table of its own.
        summary["parseCost"] = JsonSerializer.SerializeToNode(new ParseCostSummary(null, null, [], 0, 0, 0, 0, 0,
            wordsAtLimit, 0), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var json = view.ToJsonString();
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE ReviewReports SET SummaryJson = $json, SummaryDigest = $hash WHERE ReportId = $id;";
        write.Parameters.AddWithValue("$json", json);
        write.Parameters.AddWithValue("$hash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        write.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, write.ExecuteNonQuery());
    }
}
