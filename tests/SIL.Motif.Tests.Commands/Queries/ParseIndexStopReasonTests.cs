using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host.Parser;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Stops for memory or for both work and time stay distinct across the parse index, query and screen.</summary>
public sealed class ParseIndexStopReasonTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("motif-parse-index-reasons-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string AnalysisLine(string word, bool capped = false, bool timedOut = false, bool invalidShape = false) =>
        $$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"word":"{{word}}","capped":{{(capped ? "true" : "false")}},"timedOut":{{(timedOut ? "true" : "false")}},"invalidShape":{{(invalidShape ? "true" : "false")}},"analyses":[]}""" + "\n";

    private string WriteBatch(string folder, params (string Word, string Status, bool Capped, bool TimedOut)[] rows)
    {
        Directory.CreateDirectory(folder);
        var analyses = Path.Combine(folder, "analyses.jsonl");
        var tsv = Path.Combine(folder, "out.tsv");
        File.WriteAllText(analyses, string.Concat(rows.Select(row => AnalysisLine(row.Word, row.Capped, row.TimedOut))));
        File.WriteAllText(tsv, string.Concat(rows.Select((row, index) => $"{index}\t{row.Word}\t5\t{row.Status}\t-\n")));
        return analyses;
    }

    [Fact]
    public void MemoryAndCombinedStopsStayDistinctInQueryAndScreen()
    {
        var analyses = WriteBatch(_folder,
            ("memword", "MEMCAP", true, false),
            ("bothword", "TIMEOUT", true, true),
            ("workword", "CAP", true, false),
            ("timeword", "TIMEOUT", false, true),
            ("okword", "ok", false, false));

        string[] words = ["memword", "bothword", "workword", "timeword", "okword"];
        var index = RealizesParseIndex.FromBatch(analyses, words);

        using var stream = new MemoryStream();
        index.Write(stream);
        var roundTripped = RealizesParseIndex.Read(new MemoryStream(stream.ToArray()))!;

        var readings = new ParsedReadings(roundTripped, null, null);
        Assert.Equal(ReadingStates.MemoryCapped, readings.Get("memword")!.State);
        Assert.Equal(ReadingStates.CappedAndTimedOut, readings.Get("bothword")!.State);
        Assert.Equal(ReadingStates.Capped, readings.Get("workword")!.State);
        Assert.Equal(ReadingStates.TimedOut, readings.Get("timeword")!.State);
        Assert.Equal(ReadingStates.None, readings.Get("okword")!.State);
        Assert.True(readings.Get("memword")!.MayBeIncomplete);
        Assert.True(readings.Get("bothword")!.MayBeIncomplete);

        var report = readings.Report(words, classesMatter: false);
        Assert.False(report.Complete);
        Assert.Equal(1, report.Capped);
        Assert.Equal(1, report.MemoryCapped);
        Assert.Equal(1, report.TimedOut);
        Assert.Equal(1, report.CappedAndTimedOut);
        Assert.Contains("memory", report.Note!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("both", report.Note!, StringComparison.OrdinalIgnoreCase);

        var screen = FullParseScreenSource.Map(roundTripped, words);
        Assert.Equal(
            [
                ("memword", "undecided", ScreenInterimReasons.MemoryCapped),
                ("bothword", "undecided", ScreenInterimReasons.CappedAndTimedOut),
                ("workword", "undecided", ScreenInterimReasons.Capped),
                ("timeword", "undecided", ScreenInterimReasons.TimedOut),
                ("okword", "no", null),
            ],
            screen.Select(row => (row.Word, row.Outcome, row.Reason)));

        var (realizesVariants, realizesReport) = RealizesCorpusSource.Collect(
            roundTripped, (false, 0), new RealizesTarget(null, "m-1", null),
            [.. words.Select(word => (word, 1L))], CancellationToken.None);
        Assert.Equal(1, realizesReport.Capped);
        Assert.Equal(1, realizesReport.MemoryCapped);
        Assert.Equal(1, realizesReport.TimedOut);
        Assert.Equal(1, realizesReport.CappedAndTimedOut);
        var stoppedReason = Assert.Single(realizesVariants.Reasons, reason => reason.Code == RealizesReasons.ParseStopped);
        Assert.Contains("memory", stoppedReason.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("both", stoppedReason.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SecondPassOverridesFirstPassMemoryStopAndPreservesItsOwnMemoryStop()
    {
        var analyses = WriteBatch(_folder,
            ("recovered", "MEMCAP", true, false),
            ("stillmem", "MEMCAP", true, false),
            ("turnedboth", "CAP", true, false));
        WriteBatch(Path.Combine(_folder, "again"),
            ("recovered", "ok", false, false),
            ("stillmem", "MEMCAP", true, false),
            ("turnedboth", "TIMEOUT", true, true));

        string[] words = ["recovered", "stillmem", "turnedboth"];
        var index = RealizesParseIndex.FromBatch(analyses, words);
        var screen = FullParseScreenSource.Map(index, words);

        Assert.Equal(
            [
                ("recovered", "no", null),
                ("stillmem", "undecided", "memory-capped"),
                ("turnedboth", "undecided", "capped-and-timed-out"),
            ],
            screen.Select(row => (row.Word, row.Outcome, row.Reason)));
    }

    [Fact]
    public void CacheTreatsCombinedStopAsTimedOutAndMemoryStopAsDeterministic()
    {
        var analyses = WriteBatch(_folder,
            ("memword", "MEMCAP", true, false),
            ("bothword", "TIMEOUT", true, true),
            ("timeword", "TIMEOUT", false, true),
            ("workword", "CAP", true, false));
        var index = RealizesParseIndex.FromBatch(analyses, ["memword", "bothword", "timeword", "workword"]);

        var transient = RealizesParseIndexCache.TransientWords(index);
        Assert.Contains("bothword", transient);
        Assert.Contains("timeword", transient);
        Assert.DoesNotContain("memword", transient);
        Assert.DoesNotContain("workword", transient);

        var widened = RealizesParseIndexCache.TimedOutUnderShorterNet(
            Path.Combine(_folder, "missing.v10.gz"), index, new WiderNetBuilder(10_000));
        Assert.Contains("bothword", widened);
        Assert.Contains("timeword", widened);
        Assert.DoesNotContain("memword", widened);
        Assert.DoesNotContain("workword", widened);

        var (stopped, failed) = CoverageParse.Marked(index);
        Assert.Equal(4, stopped);
        Assert.Equal(0, failed);

        var checks = CoverageParse.ChecksOf(index, "none", "rev", new HashSet<string>(StringComparer.Ordinal), null);
        Assert.True(checks["memword"].Stopped);
        Assert.True(checks["bothword"].Stopped);
        Assert.True(checks["workword"].Stopped);
        Assert.True(checks["timeword"].Stopped);
    }

    private sealed class WiderNetBuilder(long timeNetMs) : IRealizesIndexBuilder
    {
        public string Identity => "wider-net";
        public long? TimeNetMs => timeNetMs;
        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void WordsExportReportKeepsMemoryAndCombinedStopsDistinct()
    {
        var export = new WordsExportFile.Content(
            WordsExportFile.HeaderOf("sha256:test", "baseline", "corpus", null, null, 4, null),
            new Dictionary<string, WordsExportWord>(StringComparer.Ordinal)
            {
                ["memword"] = new("memword", 1, "memory-capped", []),
                ["bothword"] = new("bothword", 1, "capped-and-timed-out", []),
                ["workword"] = new("workword", 1, "capped", []),
                ["timeword"] = new("timeword", 1, "timed-out", []),
            });
        var report = new ExportReadings(export, SignatureForm.Allomorphs).Report(["memword", "bothword", "workword", "timeword"]);
        Assert.False(report.Complete);
        Assert.Equal(1, report.Capped);
        Assert.Equal(1, report.MemoryCapped);
        Assert.Equal(1, report.TimedOut);
        Assert.Equal(1, report.CappedAndTimedOut);
        Assert.Contains("memory", report.Note!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("both", report.Note!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NegationIncompleteReportsMemoryAndCombinedStops()
    {
        var onlyNewStops = new ReadingsReport(false, 3, 0, 0, 0, 0, 0, "project", null, 0, MemoryCapped: 2, CappedAndTimedOut: 1);
        var refusal = MorphSeqRefusals.NegationIncomplete(onlyNewStops).Refusal;
        Assert.Contains("2 memory-capped", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("1 capped and timed out", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("2", refusal.Facts!["memoryCapped"]);
        Assert.Equal("1", refusal.Facts["cappedAndTimedOut"]);

        var legacyOnly = new ReadingsReport(false, 2, 1, 1, 0, 0, 0, "project", null);
        var legacyRefusal = MorphSeqRefusals.NegationIncomplete(legacyOnly).Refusal;
        Assert.Contains("(1 capped, 1 timed out, 0 unanswered words)", legacyRefusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("memoryCapped", legacyRefusal.Facts!.Keys);
        Assert.DoesNotContain("cappedAndTimedOut", legacyRefusal.Facts.Keys);
    }

    [Fact]
    public void WordsRetireOutcomeFallbackKeepsMemoryAndCombinedStopsInOrder()
    {
        Assert.Equal(ReadingStates.MemoryCapped, WordsAnswer.FallbackOutcome(ReadingStates.MemoryCapped));
        Assert.Equal(ReadingStates.CappedAndTimedOut, WordsAnswer.FallbackOutcome(ReadingStates.CappedAndTimedOut));
        Assert.Equal(ReadingStates.Capped, WordsAnswer.FallbackOutcome(ReadingStates.Capped));
        Assert.Equal(ReadingStates.Failed, WordsAnswer.FallbackOutcome(ReadingStates.Failed));
        Assert.Null(WordsAnswer.FallbackOutcome(ReadingStates.None));

        Assert.True(WordsAnswer.OutcomeOrder("lost") < WordsAnswer.OutcomeOrder("reduced"));
        Assert.True(WordsAnswer.OutcomeOrder("reduced") < WordsAnswer.OutcomeOrder(ReadingStates.Capped));
        Assert.True(WordsAnswer.OutcomeOrder(ReadingStates.Capped) < WordsAnswer.OutcomeOrder(ReadingStates.MemoryCapped));
        Assert.True(WordsAnswer.OutcomeOrder(ReadingStates.MemoryCapped) < WordsAnswer.OutcomeOrder(ReadingStates.CappedAndTimedOut));
        Assert.True(WordsAnswer.OutcomeOrder(ReadingStates.CappedAndTimedOut) < WordsAnswer.OutcomeOrder(ReadingStates.Failed));
        Assert.True(WordsAnswer.OutcomeOrder(ReadingStates.Failed) < WordsAnswer.OutcomeOrder(null));

        var engine = new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["form"] = "mem", ["tokens"] = 1L, ["parseState"] = ReadingStates.MemoryCapped },
                new JsonObject { ["form"] = "both", ["tokens"] = 1L, ["parseState"] = ReadingStates.CappedAndTimedOut },
                new JsonObject { ["form"] = "ok", ["tokens"] = 1L, ["parseState"] = ReadingStates.None },
            },
            ["whatIf"] = new JsonObject { ["words"] = new JsonArray() },
        };
        var reshaped = WordsAnswer.Reshape(engine, [], new JsonObject { ["subject"] = "words" });
        var outcomes = reshaped["rows"]!.AsArray()
            .Select(row => (row!["form"]!.GetValue<string>(), row["outcome"]?.GetValue<string>())).ToArray();
        Assert.Equal([("mem", "memory-capped"), ("both", "capped-and-timed-out"), ("ok", null)], outcomes);
    }
}
