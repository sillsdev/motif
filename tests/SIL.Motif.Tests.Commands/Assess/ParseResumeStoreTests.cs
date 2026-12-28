using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Assess;

public sealed class ParseResumeStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parse-resume-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder => Path.Combine(_root, "kept");

    private void WriteRun(IReadOnlyList<(string Word, string Status, bool Capped, bool TimedOut)> rows)
    {
        File.WriteAllText(Path.Combine(_root, "out.tsv"), string.Concat(rows.Select((row, i) =>
            $"{i}\t{row.Word}\tSTARTED\n{i}\t{row.Word}\t7\t{row.Status}\t-\n")));
        File.WriteAllText(Path.Combine(_root, "analyses.jsonl"), string.Concat(rows.Select((row, i) =>
            $"{{\"index\":{i},\"word\":\"{row.Word}\",\"capped\":{(row.Capped ? "true" : "false")}," +
            $"\"timedOut\":{(row.TimedOut ? "true" : "false")}}}\n")) + "{\"index\":9,\"wo");
    }

    private static string HexKey(char digit) => new(digit, 64);

    [Fact]
    public void AKeptWordKeepsItsParserWorkIntoTheResumedRow()
    {
        File.WriteAllText(Path.Combine(_root, "out.tsv"), "0\tkat\t7\tok\t-\t4200\n");
        File.WriteAllText(Path.Combine(_root, "analyses.jsonl"),
            "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"kat\",\"elapsedMs\":7," +
            "\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}\n");
        var key = HexKey('e');

        ParseResumeStore.Keep(Folder, key, _root, ["kat"]);
        var loaded = Assert.Single(ParseResumeStore.TryLoad(Folder, key, ["kat"]).Rows).Value;

        Assert.Equal(4200L, loaded.Row.ParserWork);
        var resumed = Assert.Single(SIL.Motif.Host.Parser.BatchTsvParser.Parse(
            ParseResumeStore.FormatTsvLine(0, loaded.Row) + "\n"));
        Assert.Equal(4200L, resumed.ParserWork);
    }

    [Fact]
    public void EachKeptWordNamesTheLimitThatStoppedIt()
    {
        string[] words = ["done", "work", "memory", "time", "both"];
        WriteRun([("done", "ok", false, false), ("work", "CAP", true, false), ("memory", "MEMCAP", true, false),
            ("time", "TIMEOUT", false, true), ("both", "TIMEOUT", true, true)]);
        var key = HexKey('a');

        ParseResumeStore.Keep(Folder, key, _root, words);

        Assert.Equal([null, "work-limit", "memory-limit", "time-limit", "work-and-time-limit"],
            ParseResumeStore.Read(Folder, key).Select(row => row.StoppedBy));
        Assert.Empty(ParseResumeStore.Read(Folder, HexKey('b')));
    }

    [Fact]
    public void ASecondStopAddsItsWordsToTheFirst()
    {
        var key = HexKey('a');
        WriteRun([("one", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["one"]);
        WriteRun([("two", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["two"]);

        Assert.Equal(["one", "two"], ParseResumeStore.Read(Folder, key).Select(row => row.Word).Order());
    }

    [Fact]
    public void FilesPastAWeekAndTheOldestOverTheCapExpireAndTempFilesAreIgnored()
    {
        Directory.CreateDirectory(Folder);
        var now = DateTime.UtcNow;
        string Sized(string name, long bytes, int daysOld)
        {
            var path = Path.Combine(Folder, name);
            using (var stream = File.Create(path)) stream.SetLength(bytes);
            File.SetLastWriteTimeUtc(path, now.AddDays(-daysOld));
            return path;
        }
        var newest = Sized("newest.jsonl.gz", ParseResumeStore.MaxBytes - 1, 0);
        var overTheCap = Sized("older.jsonl.gz", 2, 1);
        var stale = Sized("stale.jsonl.gz", 0, 8);
        var temp = Sized("active.jsonl.gz.1234.tmp", 0, 8);

        var expired = ParseResumeStore.Expired(Folder, now);

        Assert.DoesNotContain(newest, expired);
        Assert.DoesNotContain(temp, expired);
        Assert.Contains(overTheCap, expired);
        Assert.Contains(stale, expired);
    }

    [Fact]
    public void SingleNewestFileOverTheCapIsNotEvicted()
    {
        Directory.CreateDirectory(Folder);
        var now = DateTime.UtcNow;
        var path = Path.Combine(Folder, "huge.jsonl.gz");
        using (var stream = File.Create(path)) stream.SetLength(ParseResumeStore.MaxBytes + 1);
        File.SetLastWriteTimeUtc(path, now);

        Assert.Empty(ParseResumeStore.Expired(Folder, now));
    }

    [Fact]
    public void DamagedFileWithJsonNullIsSkippedWithoutThrowing()
    {
        var key = HexKey('c');
        Directory.CreateDirectory(Folder);
        using (var file = File.Create(ParseResumeStore.PathFor(Folder, key)))
        using (var zip = new GZipStream(file, CompressionLevel.Fastest))
        using (var writer = new StreamWriter(zip, new UTF8Encoding(false)))
        {
            writer.WriteLine(JsonSerializer.Serialize(new { Kind = ParseResumeStore.Kind, Note = "test", Key = key }));
            writer.WriteLine("null");
            writer.WriteLine("{\"Word\":\"first\",\"StoppedBy\":null,\"ElapsedMs\":5,\"Analysis\":{\"index\":0,\"word\":\"first\",\"capped\":false,\"timedOut\":false}}");
        }

        Assert.Equal(["first"], ParseResumeStore.Read(Folder, key).Select(row => row.Word));
        WriteRun([("second", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["second"]);
        Assert.Equal(["first", "second"], ParseResumeStore.Read(Folder, key).Select(row => row.Word).Order());
    }

    [Fact]
    public void UnknownTsvStatusSkipsOnlyThatRow()
    {
        var key = HexKey('d');
        File.WriteAllText(Path.Combine(_root, "out.tsv"),
            "0\tgood\t7\tok\t-\n1\tbad\t7\tFUTURE_UNKNOWN\t-\n");
        File.WriteAllText(Path.Combine(_root, "analyses.jsonl"),
            "{\"index\":0,\"word\":\"good\",\"capped\":false,\"timedOut\":false}\n" +
            "{\"index\":1,\"word\":\"bad\",\"capped\":false,\"timedOut\":false}\n");

        ParseResumeStore.Keep(Folder, key, _root, ["good", "bad"]);

        Assert.Equal(["good"], ParseResumeStore.Read(Folder, key).Select(row => row.Word));
    }

    [Fact]
    public void AnalysesWithNotParsedFlagAbortsKeep()
    {
        var key = HexKey('e');
        File.WriteAllText(Path.Combine(_root, "out.tsv"), "0\tgood\t7\tok\t-\n1\tleft\t0\tok\t-\n");
        File.WriteAllText(Path.Combine(_root, "analyses.jsonl"),
            "{\"index\":0,\"word\":\"good\",\"capped\":false,\"timedOut\":false}\n" +
            "{\"index\":1,\"word\":\"left\",\"capped\":false,\"timedOut\":false,\"notParsed\":true}\n");

        ParseResumeStore.Keep(Folder, key, _root, ["good", "left"]);

        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void NullAndDefaultWorkLimitShareTheSameKey()
    {
        var nullLimit = new PanGlossRequest.Batch(Path.Combine(_root, "a.fwdata"), ["w"], null, (ParserWorkLimit?)null);
        var defaultLimit = new PanGlossRequest.Batch(Path.Combine(_root, "a.fwdata"), ["w"], null, ParserWorkLimit.Default);

        Assert.Equal(ParseResumeStore.Key("sha", "exe", nullLimit),
            ParseResumeStore.Key("sha", "exe", defaultLimit));
    }

    [Fact]
    public void ADifferentPerWordTimeLimitKeepsTheSameKey()
    {
        var oneSecond = new PanGlossRequest.Batch(Path.Combine(_root, "a.fwdata"), ["w"], TimeSpan.FromSeconds(1));
        var twoSeconds = new PanGlossRequest.Batch(Path.Combine(_root, "a.fwdata"), ["w"], TimeSpan.FromSeconds(2));

        Assert.Equal(ParseResumeStore.Key("sha", "exe", oneSecond), ParseResumeStore.Key("sha", "exe", twoSeconds));
    }

    [Fact]
    public void EmptyAndForeignFilesCanBeOverwrittenByKeep()
    {
        var key = HexKey('f');
        Directory.CreateDirectory(Folder);
        var path = ParseResumeStore.PathFor(Folder, key);
        File.WriteAllBytes(path, []);
        Assert.Empty(ParseResumeStore.Read(Folder, key));
        WriteRun([("one", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["one"]);
        Assert.Equal(["one"], ParseResumeStore.Read(Folder, key).Select(row => row.Word));

        using (var file = File.Create(path))
        using (var zip = new GZipStream(file, CompressionLevel.Fastest))
        using (var writer = new StreamWriter(zip, new UTF8Encoding(false)))
            writer.WriteLine(JsonSerializer.Serialize(new { Kind = "other", Note = "x", Key = key }));
        Assert.Empty(ParseResumeStore.Read(Folder, key));
        WriteRun([("two", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["two"]);
        Assert.Equal(["two"], ParseResumeStore.Read(Folder, key).Select(row => row.Word));
    }

    [Fact]
    public void PreferExistingKeepsAlreadySavedRecoveredRowOverStaleStoppedRow()
    {
        var key = HexKey('1');
        WriteRun([("slow", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["slow"]);

        WriteRun([("quick", "ok", false, false), ("slow", "TIMEOUT", false, true)]);
        ParseResumeStore.Keep(Folder, key, _root, ["quick", "slow"], preferExisting: true);

        var rows = ParseResumeStore.Read(Folder, key).OrderBy(row => row.Word).ToArray();
        Assert.Equal(["quick", "slow"], rows.Select(row => row.Word));
        Assert.All(rows, row => Assert.Null(row.StoppedBy));
    }

    [Theory]
    [InlineData("append")]
    [InlineData("first-flush")]
    [InlineData("keep")]
    [InlineData("keep-preferring-existing")]
    public void AFinishedRowSavedAfterATimeStoppedOneReplacesIt(string written)
    {
        var key = HexKey('7');
        var appending = false;
        WriteValidRun([("slow", "TIMEOUT", 700, false, true, false)]);
        var stopped = ReadRun("time-limit", timedOut: true);
        Assert.True(ParseResumeStore.AppendCheckpoint(Folder, key, [stopped], ref appending));
        WriteValidRun([("slow", "ok", 900, false, false, false)]);
        if (written is "append" or "first-flush")
        {
            var initialized = written == "append" && appending;
            Assert.True(ParseResumeStore.AppendCheckpoint(Folder, key, [ReadRun(null, timedOut: false)], ref initialized));
        }
        else ParseResumeStore.Keep(Folder, key, _root, ["slow"], preferExisting: written == "keep-preferring-existing");

        AssertFinished();
        // A rewrite of the whole file keeps the finished row.
        WriteValidRun([("other", "ok", 1, false, false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["other"], preferExisting: true);
        AssertFinished();

        void AssertFinished() => Assert.Equal(900,
            ParseResumeStore.TryLoad(Folder, key, ["slow"]).Rows["slow"].Row.ElapsedMs);
    }

    private KeptParse ReadRun(string? stoppedBy, bool timedOut)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "analyses.jsonl")));
        return new KeptParse("slow", stoppedBy, timedOut ? 700 : 900, document.RootElement.Clone());
    }

    private void WriteValidRun(IReadOnlyList<(string Word, string Status, int ElapsedMs, bool Capped, bool TimedOut, bool InvalidShape)> rows)
    {
        File.WriteAllText(Path.Combine(_root, "out.tsv"), string.Concat(rows.Select((row, i) =>
            $"{i}\t{row.Word}\t{row.ElapsedMs}\t{row.Status}\t-\n")));
        File.WriteAllText(Path.Combine(_root, "analyses.jsonl"), string.Concat(rows.Select((row, i) =>
            JsonSerializer.Serialize(new
            {
                schema = "pangloss.parse-analysis",
                schemaVersion = 1,
                index = i,
                word = row.Word,
                elapsedMs = row.ElapsedMs,
                capped = row.Capped,
                timedOut = row.TimedOut,
                invalidShape = row.InvalidShape,
                analyses = Array.Empty<object>(),
                unavailable = Array.Empty<string>(),
            }) + "\n")));
    }

    [Fact]
    public void TryLoadReturnsValidRowsForMatchingKeyAndIgnoresWrongKey()
    {
        var key = HexKey('2');
        WriteValidRun([("done", "ok", 5, false, false, false), ("slow", "TIMEOUT", 700, false, true, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["done", "slow"]);

        var loaded = ParseResumeStore.TryLoad(Folder, key, ["done", "slow", "missing"]).Rows;
        Assert.Equal(["done"], loaded.Keys);
        Assert.Equal(SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, loaded["done"].Row.Outcome);
        Assert.Equal(5, loaded["done"].Row.ElapsedMs);

        Assert.Empty(ParseResumeStore.TryLoad(Folder, HexKey('3'), ["done", "slow"]).Rows);
    }

    [Fact]
    public void TryLoadIgnoresExpiredAndCorruptFilesWithoutThrowing()
    {
        var expiredKey = HexKey('4');
        WriteValidRun([("old", "ok", 5, false, false, false)]);
        ParseResumeStore.Keep(Folder, expiredKey, _root, ["old"]);
        File.SetLastWriteTimeUtc(ParseResumeStore.PathFor(Folder, expiredKey), DateTime.UtcNow.AddDays(-8));
        Assert.Empty(ParseResumeStore.TryLoad(Folder, expiredKey, ["old"]).Rows);

        var corruptKey = HexKey('5');
        File.WriteAllBytes(ParseResumeStore.PathFor(Folder, corruptKey), [0xDE, 0xAD, 0xBE, 0xEF]);
        Assert.Empty(ParseResumeStore.TryLoad(Folder, corruptKey, ["old"]).Rows);

        var mismatchedKey = HexKey('6');
        using (var file = File.Create(ParseResumeStore.PathFor(Folder, mismatchedKey)))
        using (var zip = new GZipStream(file, CompressionLevel.Fastest))
        using (var writer = new StreamWriter(zip, new UTF8Encoding(false)))
        {
            writer.WriteLine(JsonSerializer.Serialize(new { Kind = ParseResumeStore.Kind, Note = "test", Key = mismatchedKey }));
            writer.WriteLine("{\"Word\":\"badstop\",\"StoppedBy\":\"work-limit\",\"ElapsedMs\":5,\"Analysis\":{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"badstop\",\"elapsedMs\":5,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}}");
            writer.WriteLine("{\"Word\":\"badelapsed\",\"StoppedBy\":null,\"ElapsedMs\":99,\"Analysis\":{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"badelapsed\",\"elapsedMs\":5,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}}");
            writer.WriteLine("{\"Word\":\"good\",\"StoppedBy\":null,\"ElapsedMs\":5,\"Analysis\":{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"good\",\"elapsedMs\":5,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}}");
        }
        var loaded = ParseResumeStore.TryLoad(Folder, mismatchedKey, ["badstop", "badelapsed", "good"]).Rows;
        Assert.Equal(["good"], loaded.Keys);
    }

    [Fact]
    public void RemoveConsumedKeepsUnconsumedWordsAndDeletesFileWhenAllConsumed()
    {
        var key = HexKey('9');
        WriteValidRun([("one", "ok", 1, false, false, false), ("two", "ok", 2, false, false, false), ("three", "ok", 3, false, false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["one", "two", "three"],
            executableVersion: "1.2.3", executablePath: "parser", grammarWarnings: "warning: w1", warningsKnown: true);

        ParseResumeStore.RemoveConsumed(Folder, key, ["one"]);
        Assert.True(File.Exists(ParseResumeStore.PathFor(Folder, key)));
        var remaining = ParseResumeStore.TryLoad(Folder, key, ["one", "two", "three"]);
        Assert.Equal(["three", "two"], remaining.Rows.Keys.Order());
        Assert.Equal("1.2.3", remaining.ExecutableVersion);
        Assert.Equal("warning: w1", remaining.GrammarWarnings);
        Assert.True(remaining.WarningsKnown);

        ParseResumeStore.RemoveConsumed(Folder, key, ["two", "three"]);
        Assert.False(File.Exists(ParseResumeStore.PathFor(Folder, key)));
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void RemoveConsumedLeavesFileUntouchedOnCorruptOrTruncatedReadError()
    {
        var key = HexKey('a');
        WriteValidRun([("one", "ok", 1, false, false, false), ("two", "ok", 2, false, false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["one", "two"]);
        var path = ParseResumeStore.PathFor(Folder, key);
        var originalBytes = File.ReadAllBytes(path);

        // Corrupt the gzip trailer CRC/length so GZipStream throws InvalidDataException after yielding rows.
        var badTrailerBytes = (byte[])originalBytes.Clone();
        badTrailerBytes[^1] ^= 0xFF;
        File.WriteAllBytes(path, badTrailerBytes);

        ParseResumeStore.RemoveConsumed(Folder, key, ["one"]);

        Assert.True(File.Exists(path));
        Assert.Equal(badTrailerBytes, File.ReadAllBytes(path));

        // Append trailing corrupt bytes after a valid gzip member (simulating a mid-append crash).
        var withGarbageBytes = originalBytes.Concat<byte>([0x1F, 0x8B, 0xDE, 0xAD]).ToArray();
        File.WriteAllBytes(path, withGarbageBytes);

        ParseResumeStore.RemoveConsumed(Folder, key, ["one"]);

        Assert.True(File.Exists(path));
        Assert.Equal(withGarbageBytes, File.ReadAllBytes(path));

        // Completely corrupt header bytes must not delete the file either.
        byte[] corruptBytes = [0xDE, 0xAD, 0xBE, 0xEF];
        File.WriteAllBytes(path, corruptBytes);

        ParseResumeStore.RemoveConsumed(Folder, key, ["one", "two"]);

        Assert.True(File.Exists(path));
        Assert.Equal(corruptBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void RemoveConsumedLeavesFileUntouchedWhenLockedByAnotherHandle()
    {
        var key = HexKey('b');
        WriteValidRun([("one", "ok", 1, false, false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["one"]);
        var path = ParseResumeStore.PathFor(Folder, key);

        using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ParseResumeStore.RemoveConsumed(Folder, key, ["one"]);
        }

        Assert.True(File.Exists(path));
        Assert.Equal(["one"], ParseResumeStore.TryLoad(Folder, key, ["one"]).Rows.Keys);
    }

    [Fact]
    public void RemoveConsumedPreservesMalformedJsonLineInsteadOfDroppingIt()
    {
        var key = HexKey('c');
        Directory.CreateDirectory(Folder);
        var path = ParseResumeStore.PathFor(Folder, key);
        using (var file = File.Create(path))
        using (var zip = new GZipStream(file, CompressionLevel.Fastest))
        using (var writer = new StreamWriter(zip, new UTF8Encoding(false)))
        {
            writer.WriteLine(JsonSerializer.Serialize(new { Kind = ParseResumeStore.Kind, Note = "test", Key = key }));
            writer.WriteLine("{\"Word\":\"one\",\"StoppedBy\":null,\"ElapsedMs\":1,\"Analysis\":{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"one\",\"elapsedMs\":1,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}}");
            writer.WriteLine("{not valid json");
        }

        ParseResumeStore.RemoveConsumed(Folder, key, ["one"]);

        Assert.True(File.Exists(path));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var readerZip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(readerZip, Encoding.UTF8);
        var content = reader.ReadToEnd();
        Assert.DoesNotContain('\r', content);
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("{not valid json", lines);
        var words = lines.Skip(1)
            .Where(line => line != "{not valid json")
            .Select(line => JsonSerializer.Deserialize<KeptParse>(line)!.Word)
            .ToArray();
        Assert.Empty(words);
    }

    [Fact]
    public void RemoveConsumedHandlesCrlfInputAndWritesLfOutput()
    {
        var key = HexKey('d');
        Directory.CreateDirectory(Folder);
        var path = ParseResumeStore.PathFor(Folder, key);
        using (var file = File.Create(path))
        using (var zip = new GZipStream(file, CompressionLevel.Fastest))
        using (var writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\r\n" })
        {
            writer.WriteLine(JsonSerializer.Serialize(new { Kind = ParseResumeStore.Kind, Note = "test", Key = key }));
            writer.WriteLine("{\"Word\":\"one\",\"StoppedBy\":null,\"ElapsedMs\":1,\"Analysis\":{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"one\",\"elapsedMs\":1,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}}");
            writer.WriteLine("{not valid json");
        }

        ParseResumeStore.RemoveConsumed(Folder, key, ["one"]);

        Assert.True(File.Exists(path));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var readerZip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(readerZip, Encoding.UTF8);
        var content = reader.ReadToEnd();
        Assert.DoesNotContain('\r', content);
        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("{not valid json", lines);
    }

    [Fact]
    public void KeepPreservesAndMergesHeaderWarningsAndVersionMetadata()
    {
        var key = HexKey('0');
        WriteValidRun([("one", "ok", 1, false, false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["one"],
            executableVersion: "1.0.0", executablePath: "p1", grammarWarnings: "warning: a", warningsKnown: true);
        WriteValidRun([("two", "ok", 2, false, false, false)]);
        ParseResumeStore.Keep(Folder, key, _root, ["two"],
            grammarWarnings: "warning: b", warningsKnown: false);

        var loaded = ParseResumeStore.TryLoad(Folder, key, ["one", "two"]);
        Assert.Equal("1.0.0", loaded.ExecutableVersion);
        Assert.Equal("p1", loaded.ExecutablePath);
        Assert.Equal("warning: a\nwarning: b", loaded.GrammarWarnings);
        Assert.True(loaded.WarningsKnown);
    }

    [Fact]
    public void RemoveDeletesKeyFileAndRemovesFolderWhenEmpty()
    {
        var first = HexKey('7');
        var second = HexKey('8');
        WriteValidRun([("one", "ok", 1, false, false, false)]);
        ParseResumeStore.Keep(Folder, first, _root, ["one"]);
        ParseResumeStore.Keep(Folder, second, _root, ["one"]);
        Assert.True(ParseResumeStore.HasFiles(Folder));

        ParseResumeStore.Remove(Folder, first);
        Assert.False(File.Exists(ParseResumeStore.PathFor(Folder, first)));
        Assert.True(File.Exists(ParseResumeStore.PathFor(Folder, second)));
        Assert.True(Directory.Exists(Folder));

        ParseResumeStore.Remove(Folder, second);
        Assert.False(Directory.Exists(Folder));
        Assert.False(ParseResumeStore.HasFiles(Folder));
        ParseResumeStore.Remove(Folder, second); // idempotent on missing folder
    }

    [Fact]
    public void ScreenedRowIsKeptAsFinishedAndSurvivesTryLoadAndFormatTsvLine()
    {
        var key = HexKey('c');
        File.WriteAllText(Path.Combine(_root, "out.tsv"),
            "0\tkat\tSTARTED\n0\tkat\t0\tSCREENED\t-\t0\n");
        File.WriteAllText(Path.Combine(_root, "analyses.jsonl"),
            "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"kat\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[],\"screened\":true}\n");

        ParseResumeStore.Keep(Folder, key, _root, ["kat"]);

        var kept = Assert.Single(ParseResumeStore.Read(Folder, key));
        Assert.Equal("kat", kept.Word);
        Assert.Null(kept.StoppedBy);
        Assert.True(kept.Analysis.GetProperty("screened").GetBoolean());

        var loaded = Assert.Single(ParseResumeStore.TryLoad(Folder, key, ["kat"]).Rows).Value;
        Assert.Equal(SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, loaded.Row.Outcome);
        Assert.True(loaded.Row.Screened);
        Assert.Equal(0L, loaded.Row.ParserWork);
        Assert.True(loaded.Morphology.Screened);

        var tsvLine = ParseResumeStore.FormatTsvLine(3, loaded.Row);
        Assert.Equal("3\tkat\t0\tSCREENED\t-\t0", tsvLine);
        var reparsed = Assert.Single(SIL.Motif.Host.Parser.BatchTsvParser.Parse(tsvLine + "\n"));
        Assert.Equal(3, reparsed.Index);
        Assert.Equal("kat", reparsed.Word);
        Assert.Equal(0, reparsed.ElapsedMs);
        Assert.Equal(SIL.Motif.Host.Parser.WordOutcome.NoAnalysis, reparsed.Outcome);
        Assert.True(reparsed.Screened);
        Assert.Equal(0L, reparsed.ParserWork);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public void ACheckpointCutOffAnywhereGivesOnlyWordsAsWrittenAndTheNextOneKeepsThem(int zeroTail)
    {
        var key = HexKey('d');
        string[] words = ["one", "two", "three", "four"];
        var initialized = false;
        Assert.True(ParseResumeStore.AppendCheckpoint(Folder, key, [Kept("one", 11), Kept("two", 12)], ref initialized));
        Assert.True(ParseResumeStore.AppendCheckpoint(Folder, key, [Kept("three", 13), Kept("four", 14)], ref initialized));
        var path = ParseResumeStore.PathFor(Folder, key);
        var whole = File.ReadAllBytes(path);
        var written = ParseResumeStore.TryLoad(Folder, key, words).Rows
            .ToDictionary(row => row.Key, row => row.Value.AnalysisJson);
        Assert.Equal(words.Order(), written.Keys.Order());

        var partly = 0;
        for (var length = 0; length < whole.Length; length++)
        {
            // Power loss can leave the file short, or its length kept and the unwritten tail zeroed.
            File.WriteAllBytes(path, [.. whole.AsSpan(0, length), .. new byte[zeroTail]]);
            var loaded = ParseResumeStore.TryLoad(Folder, key, words).Rows;
            Assert.All(loaded, row => Assert.Equal(written[row.Key], row.Value.AnalysisJson));
            if (loaded.Count is > 0 and < 4) partly++;
        }
        Assert.True(partly > 0, "No cut left part of the file usable.");

        File.WriteAllBytes(path, whole.AsSpan(0, whole.Length - 12).ToArray());
        var good = ParseResumeStore.TryLoad(Folder, key, words).Rows.Keys.ToArray();
        var restarted = false;
        Assert.True(ParseResumeStore.AppendCheckpoint(Folder, key, [Kept("five", 15)], ref restarted));
        Assert.Equal(good.Append("five").Order(),
            ParseResumeStore.TryLoad(Folder, key, [.. words, "five"]).Rows.Keys.Order());
    }

    private static KeptParse Kept(string word, int elapsedMs) => new(word, null, elapsedMs,
        JsonSerializer.SerializeToElement(new
        {
            schema = "pangloss.parse-analysis",
            schemaVersion = 1,
            index = 0,
            word,
            elapsedMs,
            capped = false,
            timedOut = false,
            invalidShape = false,
            analyses = Array.Empty<object>(),
            unavailable = Array.Empty<string>(),
        }));
}
