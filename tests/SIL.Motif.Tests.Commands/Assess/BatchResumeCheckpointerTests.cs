using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Assess;

public sealed class BatchResumeCheckpointerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("batch-ckpt-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ResumeFolder => Path.Combine(_root, "resume");
    private string RunDirectory => Path.Combine(_root, "run");
    private static string HexKey(char digit) => new(digit, 64);

    private static string AnalysisLine(int index, string word, int elapsedMs = 5, bool capped = false, bool timedOut = false) =>
        JsonSerializer.Serialize(new
        {
            schema = "pangloss.parse-analysis",
            schemaVersion = 1,
            index,
            word,
            elapsedMs,
            capped,
            timedOut,
            invalidShape = false,
            analyses = Array.Empty<object>(),
            unavailable = Array.Empty<string>(),
        }) + "\n";

    private static string TsvLine(int index, string word, int elapsedMs = 5, string status = "ok") =>
        $"{index}\t{word}\t{elapsedMs}\t{status}\t-\n";

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private static void AppendUtf8(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public void ACheckpointKeepsEachWordsParserWork()
    {
        Directory.CreateDirectory(RunDirectory);
        var key = HexKey('f');
        var checkpointer = new BatchResumeCheckpointer(new ManualClock(), ResumeFolder, key, RunDirectory, ["alpha"],
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));
        AppendUtf8(Path.Combine(RunDirectory, "out.tsv"), "0\talpha\t5\tok\t-\t4200\n");
        AppendUtf8(Path.Combine(RunDirectory, "analyses.jsonl"), AnalysisLine(0, "alpha"));

        Assert.True(checkpointer.Check());

        Assert.Equal(4200L, ParseResumeStore.TryLoad(ResumeFolder, key, ["alpha"]).Rows["alpha"].Row.ParserWork);
    }

    [Fact]
    public void ACheckpointAndKeepPreserveParserWorkWhenHeaderNamesNonDefaultColumn()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('e');
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        AppendUtf8(tsvPath, "idx\tword\telapsed_ms\tstatus\tsignature\textra\twork_steps\n");
        AppendUtf8(tsvPath, "0\talpha\t5\tok\t-\tignored\t7777\n");
        AppendUtf8(analysesPath, AnalysisLine(0, "alpha"));

        var checkpointer = new BatchResumeCheckpointer(clock, ResumeFolder, key, RunDirectory, ["alpha", "beta"],
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));
        Assert.True(checkpointer.Check());

        // Write a second row after the first flush so Check uses the header column remembered from flush 1.
        AppendUtf8(tsvPath, "1\tbeta\t6\tok\t-\tignored\t8888\n");
        AppendUtf8(analysesPath, AnalysisLine(1, "beta", 6));
        Assert.True(checkpointer.Check());

        var loaded = ParseResumeStore.TryLoad(ResumeFolder, key, ["alpha", "beta"]).Rows;
        Assert.Equal(7777L, loaded["alpha"].Row.ParserWork);
        Assert.Equal(8888L, loaded["beta"].Row.ParserWork);

        var keepKey = HexKey('9');
        ParseResumeStore.Keep(ResumeFolder, keepKey, RunDirectory, ["alpha", "beta"]);
        var kept = ParseResumeStore.TryLoad(ResumeFolder, keepKey, ["alpha", "beta"]).Rows;
        Assert.Equal(7777L, kept["alpha"].Row.ParserWork);
        Assert.Equal(8888L, kept["beta"].Row.ParserWork);
    }

    [Fact]
    public void CheckpointsPersistCompletedRowsAndAppendSubsequentChunks()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('a');
        string[] words = ["alpha", "beta", "gamma"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            executableVersion: "1.2.3", executablePath: "parser",
            minNewRows: 100, interval: TimeSpan.FromSeconds(30));

        // Write one finished row plus an unterminated trailing JSON line.
        AppendUtf8(tsvPath, TsvLine(0, "alpha", 4) + TsvLine(1, "beta", 6));
        var betaAnalysis = AnalysisLine(1, "beta", 6);
        AppendUtf8(analysesPath, AnalysisLine(0, "alpha", 4) + betaAnalysis[..25]);

        // Before interval or row threshold elapses, nothing is written.
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(checkpointer.Check());
        Assert.False(ParseResumeStore.HasFiles(ResumeFolder));

        // After interval elapses, only complete terminated row "alpha" is flushed.
        clock.Advance(TimeSpan.FromSeconds(25));
        Assert.True(checkpointer.Check());
        var resumePath = ParseResumeStore.PathFor(ResumeFolder, key);
        Assert.True(File.Exists(resumePath));
        var firstLoad = ParseResumeStore.TryLoad(ResumeFolder, key, words);
        Assert.Equal(["alpha"], firstLoad.Rows.Keys);
        Assert.Equal("1.2.3", firstLoad.ExecutableVersion);
        var sizeAfterFirstChunk = new FileInfo(resumePath).Length;

        // Finish "beta" and add "gamma", then trigger a second chunk append.
        AppendUtf8(analysesPath, betaAnalysis[25..]);
        AppendUtf8(tsvPath, TsvLine(2, "gamma", 8));
        AppendUtf8(analysesPath, AnalysisLine(2, "gamma", 8));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(checkpointer.Check());

        // Appending a second gzip member strictly extends the file instead of rewriting chunk 1.
        var bytesAfterSecondChunk = File.ReadAllBytes(resumePath);
        Assert.True(bytesAfterSecondChunk.Length > sizeAfterFirstChunk);
        Assert.Equal(0x1F, bytesAfterSecondChunk[sizeAfterFirstChunk]);
        Assert.Equal(0x8B, bytesAfterSecondChunk[sizeAfterFirstChunk + 1]);

        var secondLoad = ParseResumeStore.TryLoad(ResumeFolder, key, words);
        Assert.Equal(["alpha", "beta", "gamma"], secondLoad.Rows.Keys.Order());
        Assert.Equal([4, 6, 8], words.Select(w => secondLoad.Rows[w].Row.ElapsedMs));
    }

    [Fact]
    public void TruncatedTrailingGzipMemberRecoversPriorRowsAndHealsOnNextRun()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('b');
        string[] words = ["alpha", "beta", "gamma"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));

        AppendUtf8(tsvPath, TsvLine(0, "alpha", 4));
        AppendUtf8(analysesPath, AnalysisLine(0, "alpha", 4));
        Assert.True(checkpointer.Check());

        AppendUtf8(tsvPath, TsvLine(1, "beta", 6));
        AppendUtf8(analysesPath, AnalysisLine(1, "beta", 6));
        Assert.True(checkpointer.Check());

        // Simulate a crash mid-append with corrupt gzip member header bytes.
        var resumePath = ParseResumeStore.PathFor(ResumeFolder, key);
        using (var append = new FileStream(resumePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            append.Write([0x1F, 0x8B, 0xDE, 0xAD], 0, 4);

        var recovered = ParseResumeStore.TryLoad(ResumeFolder, key, words);
        Assert.Equal(["alpha", "beta"], recovered.Rows.Keys.Order());

        // A new run's first checkpoint rewrites atomically, healing the corrupt tail so "gamma" loads too.
        var nextRunDir = Path.Combine(_root, "run-2");
        Directory.CreateDirectory(nextRunDir);
        var nextCheckpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, nextRunDir, ["gamma"],
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));
        AppendUtf8(Path.Combine(nextRunDir, "out.tsv"), TsvLine(0, "gamma", 9));
        AppendUtf8(Path.Combine(nextRunDir, "analyses.jsonl"), AnalysisLine(0, "gamma", 9));
        Assert.True(nextCheckpointer.Check());

        var healed = ParseResumeStore.TryLoad(ResumeFolder, key, words);
        Assert.Equal(["alpha", "beta", "gamma"], healed.Rows.Keys.Order());
    }

    [Fact]
    public void OutOfOrderTsvAndAnalysesLinesPairOnceBothArrive()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('c');
        string[] words = ["alpha"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));

        AppendUtf8(analysesPath, AnalysisLine(0, "alpha", 5));
        Assert.True(checkpointer.Check());
        Assert.False(ParseResumeStore.HasFiles(ResumeFolder));

        AppendUtf8(tsvPath, TsvLine(0, "alpha", 5));
        Assert.True(checkpointer.Check());
        Assert.Equal(["alpha"], ParseResumeStore.TryLoad(ResumeFolder, key, words).Rows.Keys);
    }

    [Fact]
    public void NotParsedMarkerInAnalysesOrTsvAbortsCheckpointing()
    {
        var clock = new ManualClock();
        var analysesRun = Path.Combine(_root, "run-notparsed-json");
        Directory.CreateDirectory(analysesRun);
        var firstKey = HexKey('d');
        var first = new BatchResumeCheckpointer(
            clock, ResumeFolder, firstKey, analysesRun, ["alpha", "left"],
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));
        AppendUtf8(Path.Combine(analysesRun, "out.tsv"), TsvLine(0, "alpha") + TsvLine(1, "left"));
        AppendUtf8(Path.Combine(analysesRun, "analyses.jsonl"),
            AnalysisLine(0, "alpha") + "{\"index\":1,\"word\":\"left\",\"notParsed\":true}\n");
        Assert.False(first.Check());
        Assert.False(ParseResumeStore.HasFiles(ResumeFolder));

        var tsvRun = Path.Combine(_root, "run-notparsed-tsv");
        Directory.CreateDirectory(tsvRun);
        var secondKey = HexKey('e');
        var second = new BatchResumeCheckpointer(
            clock, ResumeFolder, secondKey, tsvRun, ["alpha", "left"],
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));
        AppendUtf8(Path.Combine(tsvRun, "out.tsv"), TsvLine(0, "alpha") + TsvLine(1, "left", 0, "NOTPARSED"));
        AppendUtf8(Path.Combine(tsvRun, "analyses.jsonl"), AnalysisLine(0, "alpha") + AnalysisLine(1, "left", 0));
        Assert.False(second.Check());
        Assert.False(ParseResumeStore.HasFiles(ResumeFolder));
    }

    [Fact]
    public void RemoveConsumedWorksAcrossConcatenatedGzipMembers()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('f');
        string[] words = ["alpha", "beta", "gamma"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));

        AppendUtf8(tsvPath, TsvLine(0, "alpha", 1));
        AppendUtf8(analysesPath, AnalysisLine(0, "alpha", 1));
        Assert.True(checkpointer.Check());

        AppendUtf8(tsvPath, TsvLine(1, "beta", 2) + TsvLine(2, "gamma", 3));
        AppendUtf8(analysesPath, AnalysisLine(1, "beta", 2) + AnalysisLine(2, "gamma", 3));
        Assert.True(checkpointer.Check());

        ParseResumeStore.RemoveConsumed(ResumeFolder, key, ["alpha", "gamma"]);
        Assert.Equal(["beta"], ParseResumeStore.TryLoad(ResumeFolder, key, words).Rows.Keys);

        ParseResumeStore.RemoveConsumed(ResumeFolder, key, ["beta"]);
        Assert.False(File.Exists(ParseResumeStore.PathFor(ResumeFolder, key)));
        Assert.False(Directory.Exists(ResumeFolder));
    }

    [Fact]
    public void MinNewRowsThresholdFlushesWithoutWaitingForInterval()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('1');
        string[] words = ["alpha", "beta"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            minNewRows: 2, interval: TimeSpan.FromMinutes(10));

        AppendUtf8(tsvPath, TsvLine(0, "alpha", 1));
        AppendUtf8(analysesPath, AnalysisLine(0, "alpha", 1));
        Assert.True(checkpointer.Check());
        Assert.False(ParseResumeStore.HasFiles(ResumeFolder));

        AppendUtf8(tsvPath, TsvLine(1, "beta", 2));
        AppendUtf8(analysesPath, AnalysisLine(1, "beta", 2));
        Assert.True(checkpointer.Check());
        Assert.Equal(["alpha", "beta"], ParseResumeStore.TryLoad(ResumeFolder, key, words).Rows.Keys.Order());
    }

    [Fact]
    public void MidRunNotParsedAfterPriorFlushDeletesCheckpointFile()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('2');
        string[] words = ["alpha", "left"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));

        // First flush saves "alpha" to disk.
        AppendUtf8(tsvPath, TsvLine(0, "alpha", 4));
        AppendUtf8(analysesPath, AnalysisLine(0, "alpha", 4));
        Assert.True(checkpointer.Check());
        Assert.True(File.Exists(ParseResumeStore.PathFor(ResumeFolder, key)));

        // Subsequent NOTPARSED row aborts and removes the earlier flushed checkpoint.
        AppendUtf8(tsvPath, TsvLine(1, "left", 0, "NOTPARSED"));
        AppendUtf8(analysesPath, "{\"index\":1,\"word\":\"left\",\"notParsed\":true}\n");
        Assert.False(checkpointer.Check());
        Assert.False(File.Exists(ParseResumeStore.PathFor(ResumeFolder, key)));
        Assert.False(ParseResumeStore.HasFiles(ResumeFolder));
    }

    [Fact]
    public void LeadingBomInTsvAndMalformedAnalysisIndexDoNotDropValidRowsOrThrow()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('3');
        string[] words = ["alpha", "beta"];
        var tsvPath = Path.Combine(RunDirectory, "out.tsv");
        var analysesPath = Path.Combine(RunDirectory, "analyses.jsonl");
        var checkpointer = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, RunDirectory, words,
            minNewRows: 1, interval: TimeSpan.FromSeconds(30));

        AppendUtf8(tsvPath, "\uFEFF" + TsvLine(0, "alpha", 3) + TsvLine(1, "beta", 5));
        AppendUtf8(analysesPath,
            "{\"index\":99999999999999999999,\"word\":\"bad\"}\n" +
            AnalysisLine(0, "alpha", 3) +
            AnalysisLine(1, "beta", 5));

        Assert.True(checkpointer.Check());
        var loaded = ParseResumeStore.TryLoad(ResumeFolder, key, words);
        Assert.Equal(["alpha", "beta"], loaded.Rows.Keys.Order());
    }

    [Fact]
    public void AppendCheckpointReplacesUnavailableVersionWithValidVersion()
    {
        Directory.CreateDirectory(RunDirectory);
        var clock = new ManualClock();
        var key = HexKey('4');
        string[] words = ["alpha", "beta"];
        var firstRun = Path.Combine(_root, "run-unavail");
        Directory.CreateDirectory(firstRun);
        var first = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, firstRun, ["alpha"],
            executableVersion: "unavailable", minNewRows: 1);
        AppendUtf8(Path.Combine(firstRun, "out.tsv"), TsvLine(0, "alpha", 2));
        AppendUtf8(Path.Combine(firstRun, "analyses.jsonl"), AnalysisLine(0, "alpha", 2));
        Assert.True(first.Check());

        var secondRun = Path.Combine(_root, "run-valid");
        Directory.CreateDirectory(secondRun);
        var second = new BatchResumeCheckpointer(
            clock, ResumeFolder, key, secondRun, ["beta"],
            executableVersion: "2.3.4", minNewRows: 1);
        AppendUtf8(Path.Combine(secondRun, "out.tsv"), TsvLine(0, "beta", 4));
        AppendUtf8(Path.Combine(secondRun, "analyses.jsonl"), AnalysisLine(0, "beta", 4));
        Assert.True(second.Check());

        var loaded = ParseResumeStore.TryLoad(ResumeFolder, key, words);
        Assert.Equal("2.3.4", loaded.ExecutableVersion);
    }
}
