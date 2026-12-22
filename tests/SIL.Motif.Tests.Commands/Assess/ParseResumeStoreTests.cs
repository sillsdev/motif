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

    [Fact]
    public void EachKeptWordNamesTheLimitThatStoppedIt()
    {
        string[] words = ["done", "work", "memory", "time", "both"];
        WriteRun([("done", "ok", false, false), ("work", "CAP", true, false), ("memory", "MEMCAP", true, false),
            ("time", "TIMEOUT", false, true), ("both", "TIMEOUT", true, true)]);

        ParseResumeStore.Keep(Folder, "k", _root, words);

        Assert.Equal([null, "work-limit", "memory-limit", "time-limit", "work-and-time-limit"],
            ParseResumeStore.Read(Folder, "k").Select(row => row.StoppedBy));
        Assert.Empty(ParseResumeStore.Read(Folder, "another"));
    }

    [Fact]
    public void ASecondStopAddsItsWordsToTheFirst()
    {
        WriteRun([("one", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, "k", _root, ["one"]);
        WriteRun([("two", "ok", false, false)]);
        ParseResumeStore.Keep(Folder, "k", _root, ["two"]);

        Assert.Equal(["one", "two"], ParseResumeStore.Read(Folder, "k").Select(row => row.Word).Order());
    }

    [Fact]
    public void FilesPastAWeekAndTheOldestOverTheCapExpire()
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
        var newest = Sized("newest", ParseResumeStore.MaxBytes - 1, 0);
        var overTheCap = Sized("older", 2, 1);
        var stale = Sized("stale", 0, 8);

        var expired = ParseResumeStore.Expired(Folder, now);

        Assert.DoesNotContain(newest, expired);
        Assert.Contains(overTheCap, expired);
        Assert.Contains(stale, expired);
    }
}
