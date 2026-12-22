using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.PanGloss;

/// <summary>One word a stopped parse finished with: what the parser wrote, and which limit stopped it, if one did.</summary>
internal sealed record KeptParse(string Word, string? StoppedBy, int ElapsedMs, JsonElement Analysis);

/// <summary>
/// Keeps the words a stopped parse had finished, one file per grammar, parser and work limit, beside the project
/// store. The files are not Assessments: no store row names them and no result is read from them.
/// </summary>
internal static class ParseResumeStore
{
    internal const string Kind = "motif-parse-resume";
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    internal const long MaxBytes = 200L * 1024 * 1024;
    private const string Extension = ".jsonl.gz";

    private sealed record Header(string Kind, string Note, string Key);

    /// <summary>Names the inputs that can change an answer; time limits are left out.</summary>
    internal static string Key(string grammarSha256, string executableSha256, PanGlossRequest.Batch batch) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', grammarSha256,
            executableSha256, batch.PerWordParserWorkLimit?.ToString() ?? "default",
            batch.CollectMorphSpans ? "spans" : "plain"))));

    internal static string PathFor(string folder, string key) => Path.Combine(folder, key + Extension);

    /// <summary>
    /// Merges the finished rows in <paramref name="runDirectory"/> into the file for <paramref name="key"/>.
    /// Best effort: a failure leaves the run's own outcome as it was.
    /// </summary>
    internal static void Keep(string folder, string key, string runDirectory, IReadOnlyList<string> words)
    {
        try
        {
            var kept = new Dictionary<string, KeptParse>(StringComparer.Ordinal);
            foreach (var row in Read(folder, key)) kept[row.Word] = row;
            var found = Finished(runDirectory, words).ToArray();
            if (found.Length == 0) return;
            foreach (var row in found) kept[row.Word] = row;

            Directory.CreateDirectory(folder);
            var path = PathFor(folder, key);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new GZipStream(file, CompressionLevel.Fastest))
            using (var writer = new StreamWriter(zip, new UTF8Encoding(false)))
            {
                writer.WriteLine(JsonSerializer.Serialize(new Header(Kind,
                    "Words kept from a parse that stopped. This is not an Assessment.", key)));
                foreach (var row in kept.Values) writer.WriteLine(JsonSerializer.Serialize(row));
            }
            File.Move(temporary, path, overwrite: true);
            foreach (var old in Expired(folder, DateTime.UtcNow)) File.Delete(old);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or InvalidOperationException) { }
    }

    /// <summary>The rows kept under <paramref name="key"/>; a missing, foreign or damaged file has none.</summary>
    internal static IReadOnlyList<KeptParse> Read(string folder, string key)
    {
        var path = PathFor(folder, key);
        if (!File.Exists(path)) return [];
        try
        {
            using var reader = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
            if (reader.ReadLine() is not { } first || JsonSerializer.Deserialize<Header>(first) is not { } header ||
                header.Kind != Kind || header.Key != key)
                return [];
            var rows = new List<KeptParse>();
            while (reader.ReadLine() is { } line) rows.Add(JsonSerializer.Deserialize<KeptParse>(line)!);
            return rows;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException) { return []; }
    }

    /// <summary>The files past their age, and then the oldest ones over the folder's size cap.</summary>
    internal static IReadOnlyList<string> Expired(string folder, DateTime utcNow)
    {
        if (!Directory.Exists(folder)) return [];
        var expired = new List<string>();
        long bytes = 0;
        foreach (var file in new DirectoryInfo(folder).GetFiles().OrderByDescending(file => file.LastWriteTimeUtc))
        {
            if (utcNow - file.LastWriteTimeUtc <= MaxAge) bytes += file.Length;
            if (utcNow - file.LastWriteTimeUtc > MaxAge || bytes > MaxBytes) expired.Add(file.FullName);
        }
        return expired;
    }

    private static IEnumerable<KeptParse> Finished(string runDirectory, IReadOnlyList<string> words)
    {
        var results = Path.Combine(runDirectory, "out.tsv");
        var analyses = Path.Combine(runDirectory, "analyses.jsonl");
        if (!File.Exists(results) || !File.Exists(analyses)) yield break;
        var rows = new Dictionary<int, WordAnalysis>();
        foreach (var row in BatchTsvParser.Parse(string.Join('\n', TerminatedLines(results)))) rows[row.Index] = row;
        foreach (var line in TerminatedLines(analyses))
        {
            KeptParse? kept = null;
            try
            {
                using var document = JsonDocument.Parse(line.TrimStart('\uFEFF'));
                var root = document.RootElement;
                var index = root.GetProperty("index").GetInt32();
                if (rows.TryGetValue(index, out var row) && index < words.Count && row.Word == words[index] &&
                    root.GetProperty("word").GetString() == row.Word)
                    kept = new KeptParse(row.Word, StoppedBy(row.Outcome, root), row.ElapsedMs, root.Clone());
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException
                or InvalidOperationException) { }
            if (kept is not null) yield return kept;
        }
    }

    // The batch's result row alone says that memory, not work, stopped a word.
    private static string? StoppedBy(WordOutcome outcome, JsonElement analysis) => outcome switch
    {
        WordOutcome.MemoryCapped => "memory-limit",
        _ when analysis.GetProperty("capped").GetBoolean() && analysis.GetProperty("timedOut").GetBoolean() =>
            "work-and-time-limit",
        WordOutcome.Capped => "work-limit",
        WordOutcome.TimedOut => "time-limit",
        _ => null,
    };

    // A killed parser can leave its last line half written.
    private static IEnumerable<string> TerminatedLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        var end = text.LastIndexOf('\n');
        return end < 0 ? [] : text[..end].Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0);
    }
}
