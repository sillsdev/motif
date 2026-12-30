using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.PanGloss;

/// <summary>One word a stopped parse finished with: what the parser wrote, and which limit stopped it, if one did.</summary>
internal sealed record KeptParse(string Word, string? StoppedBy, int ElapsedMs, JsonElement Analysis,
    long? ParserWork = null);

/// <summary>A validated kept word ready to merge into a resumed batch.</summary>
internal sealed record ResumedParse(WordAnalysis Row, ParseWordEvidence Morphology, string AnalysisJson);

/// <summary>Validated kept rows and the header metadata saved with them.</summary>
internal sealed record LoadedResume(
    IReadOnlyDictionary<string, ResumedParse> Rows,
    string? ExecutableVersion = null,
    string? ExecutablePath = null,
    string? GrammarWarnings = null,
    bool WarningsKnown = false);

/// <summary>
/// Keeps the words a stopped parse had finished, one file per <see cref="ParseInputs.Key"/>, beside the project
/// store. The files are not Assessments: no store row names them and no result is read from them directly.
/// </summary>
internal static class ParseResumeStore
{
    private static readonly JsonSerializerOptions AnalysisJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    // Rows of the earlier kind hold no parser work, so their files are not read.
    internal const string Kind = "motif-parse-resume-work";
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    internal const long MaxBytes = 200L * 1024 * 1024;
    internal const string Extension = ".jsonl.gz";
    private static readonly object[] PathLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    private sealed record Header(string Kind, string Note, string Key)
    {
        public string? ExecutableVersion { get; init; }
        public string? ExecutablePath { get; init; }
        public string? GrammarWarnings { get; init; }
        public bool WarningsKnown { get; init; }
    }

    /// <summary>The <see cref="ParseInputs.Key"/> rows are kept under.</summary>
    internal static string Key(string grammarSha256, string executableSha256, PanGlossRequest.Batch batch) =>
        ParseInputs.Of(grammarSha256, executableSha256, batch).Key;

    internal static string PathFor(string folder, string key)
    {
        if (key.Length == 0 || !key.All(Uri.IsHexDigit))
            throw new ArgumentException("A parse-resume key must be hexadecimal.", nameof(key));
        return Path.Combine(folder, key + Extension);
    }

    /// <summary>
    /// Merges the finished rows in <paramref name="runDirectory"/> into the file for <paramref name="key"/>.
    /// Best effort: a failure leaves the run's own outcome as it was.
    /// </summary>
    internal static void Keep(string folder, string key, string runDirectory, IReadOnlyList<string> words,
        bool preferExisting = false, string? executableVersion = null, string? executablePath = null,
        string? grammarWarnings = null, bool warningsKnown = false)
    {
        string? temporary = null;
        var moved = false;
        var createdFolder = false;
        try
        {
            var results = Path.Combine(runDirectory, "out.tsv");
            var analyses = Path.Combine(runDirectory, "analyses.jsonl");
            if (!File.Exists(results) || !File.Exists(analyses)) return;

            var path = PathFor(folder, key);
            var gate = PathLocks[(StringComparer.Ordinal.GetHashCode(path) & int.MaxValue) % PathLocks.Length];
            lock (gate)
            {
                var rows = ReadTsvRows(results);
                if (rows.Count == 0) return;

                var existingHeader = ReadHeader(folder, key);
                var mergedVersion = executableVersion ?? existingHeader?.ExecutableVersion;
                var mergedPath = executablePath ?? existingHeader?.ExecutablePath;
                var mergedWarnings = MergeWarnings(existingHeader?.GrammarWarnings, grammarWarnings);
                var mergedWarningsKnown = warningsKnown || existingHeader?.WarningsKnown == true;

                var written = new WrittenWords();
                var wroteAnyNew = false;
                FileStream? file = null;
                GZipStream? zip = null;
                StreamWriter? writer = null;
                void EnsureWriter()
                {
                    if (writer is not null) return;
                    createdFolder = !Directory.Exists(folder);
                    Directory.CreateDirectory(folder);
                    temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
                    zip = new GZipStream(file, CompressionLevel.Fastest);
                    writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\n" };
                    writer.WriteLine(JsonSerializer.Serialize(new Header(Kind,
                        "Words kept from a parse that stopped. This is not an Assessment.", key)
                    {
                        ExecutableVersion = mergedVersion,
                        ExecutablePath = mergedPath,
                        GrammarWarnings = mergedWarnings,
                        WarningsKnown = mergedWarningsKnown,
                    }));
                }
                void CopyExisting()
                {
                    // Copy earlier kept words without buffering the whole file.
                    foreach (var existing in EnumerateKept(folder, key))
                    {
                        if (!written.Claim(existing)) continue;
                        EnsureWriter();
                        writer!.WriteLine(JsonSerializer.Serialize(existing));
                    }
                }
                var metadataImproved = existingHeader is not null && (
                    (existingHeader.ExecutableVersion is null && mergedVersion is not null) ||
                    (existingHeader.ExecutablePath is null && mergedPath is not null) ||
                    (!existingHeader.WarningsKnown && mergedWarningsKnown) ||
                    !string.Equals(existingHeader.GrammarWarnings, mergedWarnings, StringComparison.Ordinal));
                try
                {
                    if (preferExisting) CopyExisting();
                    foreach (var line in TerminatedLines(analyses))
                    {
                        var trimmed = line.TrimStart('\uFEFF');
                        if (BatchNotParsed.TryReadNotParsedLine(trimmed, out _)) return;
                        KeptParse? kept = null;
                        try
                        {
                            using var document = JsonDocument.Parse(trimmed);
                            var root = document.RootElement;
                            if (root.ValueKind != JsonValueKind.Object) continue;
                            var index = root.GetProperty("index").GetInt32();
                            if (rows.TryGetValue(index, out var row) && index >= 0 && index < words.Count &&
                                row.Word == words[index] && root.GetProperty("word").GetString() == row.Word)
                                kept = new KeptParse(row.Word, StoppedBy(row.Outcome, root), row.ElapsedMs, root.Clone(),
                                    row.ParserWork);
                        }
                        catch (Exception exception) when (exception is JsonException or KeyNotFoundException
                            or InvalidOperationException) { }
                        if (kept is null || !written.Claim(kept)) continue;

                        EnsureWriter();
                        writer!.WriteLine(JsonSerializer.Serialize(kept));
                        wroteAnyNew = true;
                    }

                    if (!wroteAnyNew && !metadataImproved) return;
                    if (!preferExisting) CopyExisting();
                    if (writer is null) return;
                }
                finally
                {
                    writer?.Dispose();
                    zip?.Dispose();
                    file?.Dispose();
                }

                MoveWithRetry(temporary!, path);
                moved = true;
                DeleteExpired(folder, DateTime.UtcNow);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or InvalidOperationException or ArgumentException or OutOfMemoryException) { }
        finally
        {
            if (!moved && temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            if (!moved && createdFolder)
                try { Directory.Delete(folder, recursive: false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Appends newly finished rows from a live parse into the file for <paramref name="key"/> without rewriting
    /// earlier chunks after the first flush of a run. Creates or repairs the file atomically on the first flush,
    /// then appends one gzip member per subsequent flush. Best effort.
    /// </summary>
    internal static bool AppendCheckpoint(
        string folder, string key, IReadOnlyList<KeptParse> rows,
        ref bool initialized,
        string? executableVersion = null, string? executablePath = null)
    {
        if (rows.Count == 0) return false;
        string? temporary = null;
        var moved = false;
        var createdFolder = false;
        try
        {
            var path = PathFor(folder, key);
            var gate = PathLocks[(StringComparer.Ordinal.GetHashCode(path) & int.MaxValue) % PathLocks.Length];
            lock (gate)
            {
                var nowUtc = DateTime.UtcNow;
                if (initialized && File.Exists(path) && nowUtc - File.GetLastWriteTimeUtc(path) <= MaxAge)
                {
                    using var append = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    using (var zip = new GZipStream(append, CompressionLevel.Fastest, leaveOpen: true))
                    using (var writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\n" })
                    {
                        foreach (var row in rows)
                            writer.WriteLine(JsonSerializer.Serialize(row));
                    }
                    append.Flush(flushToDisk: false);
                    return true;
                }

                var existingHeader = ReadHeader(folder, key);
                var mergedVersion = !string.IsNullOrEmpty(existingHeader?.ExecutableVersion) &&
                    !string.Equals(existingHeader.ExecutableVersion, "unavailable", StringComparison.OrdinalIgnoreCase)
                        ? existingHeader.ExecutableVersion
                        : executableVersion;
                var mergedPath = existingHeader?.ExecutablePath ?? executablePath;
                var header = new Header(Kind,
                    "Words kept from a parse that stopped. This is not an Assessment.", key)
                {
                    ExecutableVersion = mergedVersion,
                    ExecutablePath = mergedPath,
                    GrammarWarnings = existingHeader?.GrammarWarnings,
                    WarningsKnown = existingHeader?.WarningsKnown == true,
                };
                var written = new WrittenWords();
                createdFolder = !Directory.Exists(folder);
                Directory.CreateDirectory(folder);
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                using (var zip = new GZipStream(file, CompressionLevel.Fastest))
                using (var writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\n" })
                {
                    writer.WriteLine(JsonSerializer.Serialize(header));
                    foreach (var existing in EnumerateKept(folder, key))
                    {
                        if (!written.Claim(existing)) continue;
                        writer.WriteLine(JsonSerializer.Serialize(existing));
                    }
                    foreach (var row in rows)
                    {
                        if (!written.Claim(row)) continue;
                        writer.WriteLine(JsonSerializer.Serialize(row));
                    }
                }
                MoveWithRetry(temporary, path);
                moved = true;
                initialized = true;
                DeleteExpired(folder, nowUtc);
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            initialized = false;
            return false;
        }
        finally
        {
            if (!moved && temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            if (!moved && createdFolder)
                try { Directory.Delete(folder, recursive: false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Names the limit that stopped a finished word, or null when it finished normally.</summary>
    internal static string? StoppedBy(WordOutcome outcome, JsonElement analysis) => outcome switch
    {
        WordOutcome.MemoryCapped => "memory-limit",
        _ when analysis.GetProperty("capped").GetBoolean() && analysis.GetProperty("timedOut").GetBoolean() =>
            "work-and-time-limit",
        WordOutcome.Capped => "work-limit",
        WordOutcome.TimedOut => "time-limit",
        _ => null,
    };

    /// <summary>Whether <paramref name="folder"/> exists and contains at least one parse-resume file.</summary>
    internal static bool HasFiles(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return false;
        try { return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*" + Extension).Any(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Every finished word kept in <paramref name="folder"/>, with the key it is kept under.</summary>
    internal static HashSet<(string Key, string Word)> KeptWords(string folder)
    {
        if (!HasFiles(folder)) return [];
        return Directory.EnumerateFiles(folder, "*" + Extension)
            .Select(file => Path.GetFileName(file)[..^Extension.Length])
            .Where(key => key.Length > 0 && key.All(Uri.IsHexDigit))
            .SelectMany(key => EnumerateKept(folder, key).Select(kept => (key, kept.Word)))
            .ToHashSet();
    }

    /// <summary>The rows kept under <paramref name="key"/>; a missing, expired, foreign or damaged file has none.</summary>
    internal static IReadOnlyList<KeptParse> Read(string folder, string key) => EnumerateKept(folder, key).ToArray();

    /// <summary>
    /// Loads valid kept rows and header metadata for <paramref name="words"/> under <paramref name="key"/>.
    /// Missing, expired, foreign, unreadable or damaged files and rows are skipped without throwing.
    /// </summary>
    internal static LoadedResume TryLoad(
        string folder, string key, IReadOnlyCollection<string> words)
    {
        var loaded = new Dictionary<string, ResumedParse>(StringComparer.Ordinal);
        if (words.Count == 0 || string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(key))
            return new LoadedResume(loaded);
        var header = ReadHeader(folder, key);
        if (header is null) return new LoadedResume(loaded);
        var wanted = words as HashSet<string> ?? new HashSet<string>(words, StringComparer.Ordinal);
        var guidPool = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kept in EnumerateKept(folder, key))
        {
            if (!wanted.Contains(kept.Word) || loaded.ContainsKey(kept.Word)) continue;
            if (kept.ElapsedMs < 0 || kept.Analysis.ValueKind != JsonValueKind.Object) continue;
            string raw;
            ParseWordEvidence? morph;
            try
            {
                raw = kept.Analysis.GetRawText();
                morph = ParseMorphEvidence.Deserialize(raw);
                if (morph is null ||
                    morph.Schema != ParseMorphEvidence.Schema ||
                    morph.SchemaVersion != ParseMorphEvidence.SchemaVersion ||
                    !string.Equals(morph.Word, kept.Word, StringComparison.Ordinal) ||
                    morph.ElapsedMs != kept.ElapsedMs)
                    continue;
                morph = ParseMorphEvidence.ValidateRowShape(morph, guidPool);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException
                or InvalidDataException or InvalidOperationException or OutOfMemoryException)
            {
                continue;
            }
            if (!TryOutcomeFor(kept.StoppedBy, morph, out var outcome)) continue;
            var signature = outcome == WordOutcome.Analysed
                ? (morph.Analyses.Count > 0 ? "analysed" : "unavailable")
                : "-";
            var row = new WordAnalysis(0, kept.Word, kept.ElapsedMs, outcome, signature)
            {
                Morphology = morph,
                Screened = morph.Screened,
                ParserWork = morph.Screened ? 0 : kept.ParserWork,
            };
            loaded[kept.Word] = new ResumedParse(row, morph, raw);
        }
        return new LoadedResume(loaded, header.ExecutableVersion, header.ExecutablePath,
            header.GrammarWarnings, header.WarningsKnown);
    }

    /// <summary>
    /// Removes <paramref name="consumedWords"/> from the kept file for <paramref name="key"/>. Deletes the file
    /// (and removes <paramref name="folder"/> when empty) only when no unconsumed rows remain.
    /// Best effort: I/O failures never mask a saved Assessment.
    /// </summary>
    internal static void RemoveConsumed(string folder, string key, IReadOnlyCollection<string> consumedWords)
    {
        if (consumedWords.Count == 0) return;
        string? temporary = null;
        var moved = false;
        try
        {
            var path = PathFor(folder, key);
            var gate = PathLocks[(StringComparer.Ordinal.GetHashCode(path) & int.MaxValue) % PathLocks.Length];
            lock (gate)
            {
                if (!File.Exists(path)) return;
                var consumed = consumedWords as HashSet<string> ?? new HashSet<string>(consumedWords, StringComparer.Ordinal);
                var keptAny = false;
                var removedAny = false;
                FileStream? file = null;
                GZipStream? zip = null;
                StreamWriter? writer = null;
                void EnsureWriter(Header header)
                {
                    if (writer is not null) return;
                    temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
                    zip = new GZipStream(file, CompressionLevel.Fastest);
                    writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\n" };
                    writer.WriteLine(JsonSerializer.Serialize(header));
                }
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge) return;
                    using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var inputZip = new GZipStream(input, CompressionMode.Decompress);
                    using var reader = new StreamReader(inputZip, Encoding.UTF8);
                    var first = reader.ReadLine();
                    if (first is null) return;
                    var header = JsonSerializer.Deserialize<Header>(first);
                    if (header is null || header.Kind != Kind || header.Key != key) return;

                    while (reader.ReadLine() is { } line)
                    {
                        KeptParse? existing = null;
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<KeptParse>(line);
                            if (parsed is not null && !string.IsNullOrEmpty(parsed.Word)) existing = parsed;
                        }
                        catch (Exception exception) when (exception is JsonException or OutOfMemoryException)
                        {
                            // Preserve unreadable lines rather than silently dropping potentially unconsumed rows.
                            EnsureWriter(header);
                            writer!.WriteLine(line);
                            keptAny = true;
                            continue;
                        }
                        if (existing is null) continue;
                        if (consumed.Contains(existing.Word))
                        {
                            removedAny = true;
                            continue;
                        }
                        EnsureWriter(header);
                        writer!.WriteLine(JsonSerializer.Serialize(existing));
                        keptAny = true;
                    }
                }
                finally
                {
                    writer?.Dispose();
                    zip?.Dispose();
                    file?.Dispose();
                }

                if (!removedAny) return;
                if (!keptAny)
                {
                    if (File.Exists(path)) File.Delete(path);
                    if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                        Directory.Delete(folder, recursive: false);
                    return;
                }
                if (temporary is not null)
                {
                    MoveWithRetry(temporary, path);
                    moved = true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or ArgumentException or OutOfMemoryException) { }
        finally
        {
            if (!moved && temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? MergeWarnings(string? first, string? second)
    {
        var lines = BatchInvocationEvidence.SplitWarnings(first)
            .Concat(BatchInvocationEvidence.SplitWarnings(second))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return lines.Length == 0 ? null : string.Join('\n', lines);
    }

    private static Header? ReadHeader(string folder, string key)
    {
        try
        {
            var path = PathFor(folder, key);
            if (!File.Exists(path)) return null;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var zip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(zip, Encoding.UTF8);
            var first = reader.ReadLine();
            if (first is null) return null;
            var header = JsonSerializer.Deserialize<Header>(first);
            return header is not null && header.Kind == Kind && header.Key == key ? header : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the kept file for <paramref name="key"/> and deletes <paramref name="folder"/> when empty.
    /// Best effort: I/O failures never mask a saved Assessment.
    /// </summary>
    internal static void Remove(string folder, string key)
    {
        try
        {
            var path = PathFor(folder, key);
            var gate = PathLocks[(StringComparer.Ordinal.GetHashCode(path) & int.MaxValue) % PathLocks.Length];
            lock (gate)
            {
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder, recursive: false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>Formats a resumed row in <see cref="BatchTsvParser"/>'s five-column TSV layout.</summary>
    internal static string FormatTsvLine(int index, WordAnalysis row)
    {
        var status = row.Outcome switch
        {
            WordOutcome.NoAnalysis when row.Screened => "SCREENED",
            WordOutcome.Analysed or WordOutcome.NoAnalysis => "ok",
            WordOutcome.TimedOut => "TIMEOUT",
            WordOutcome.Capped => "CAP",
            WordOutcome.MemoryCapped => "MEMCAP",
            WordOutcome.Skipped => "SKIPPED",
            _ => throw new ArgumentOutOfRangeException(nameof(row)),
        };
        var signature = row.Outcome == WordOutcome.Analysed && row.Signature == "-" ? "analysed" : row.Signature;
        var line = string.Create(CultureInfo.InvariantCulture, $"{index}\t{row.Word}\t{row.ElapsedMs}\t{status}\t{signature}");
        var work = row.Screened ? 0 : row.ParserWork;
        return work is { } steps ? line + "\t" + steps.ToString(CultureInfo.InvariantCulture) : line;
    }

    /// <summary>Rewrites the row's <c>index</c> member so merged <c>analyses.jsonl</c> lines stay sequential.</summary>
    internal static string RewriteAnalysisIndex(string rawJson, int index)
    {
        if (JsonNode.Parse(rawJson) is not JsonObject node)
            throw new InvalidDataException("Kept parse analysis row is not a JSON object.");
        node["index"] = index;
        return node.ToJsonString(AnalysisJsonOptions);
    }

    private static bool TryOutcomeFor(string? stoppedBy, ParseWordEvidence morph, out WordOutcome outcome)
    {
        if (morph.InvalidShape)
        {
            if (stoppedBy is not null) { outcome = default; return false; }
            outcome = WordOutcome.Skipped;
            return true;
        }
        switch (stoppedBy)
        {
            case "memory-limit":
                if (!morph.Capped) { outcome = default; return false; }
                outcome = WordOutcome.MemoryCapped;
                return true;
            case "work-limit":
                if (!morph.Capped || morph.TimedOut) { outcome = default; return false; }
                outcome = WordOutcome.Capped;
                return true;
            case null:
                if (morph.Capped || morph.TimedOut) { outcome = default; return false; }
                outcome = morph.Analyses.Count + morph.Unavailable.Count > 0
                    ? WordOutcome.Analysed
                    : WordOutcome.NoAnalysis;
                return true;
            // A row that time stopped lands here too: another run's time limit or load may let the word finish.
            default:
                outcome = default;
                return false;
        }
    }

    /// <summary>Which words a rewrite has a row for; a time-stopped row never keeps a finished one out.</summary>
    private sealed class WrittenWords
    {
        private readonly HashSet<string> _usable = new(StringComparer.Ordinal);
        private readonly HashSet<string> _stoppedByTime = new(StringComparer.Ordinal);

        internal bool Claim(KeptParse row) => row.StoppedBy is "time-limit" or "work-and-time-limit"
            ? !_usable.Contains(row.Word) && _stoppedByTime.Add(row.Word)
            : _usable.Add(row.Word);
    }

    private static IEnumerable<KeptParse> EnumerateKept(string folder, string key)
    {
        string path;
        try { path = PathFor(folder, key); }
        catch (ArgumentException) { yield break; }
        if (!File.Exists(path)) yield break;
        FileStream? stream = null;
        GZipStream? zip = null;
        StreamReader? reader = null;
        try
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge) yield break;
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                zip = new GZipStream(stream, CompressionMode.Decompress);
                reader = new StreamReader(zip, Encoding.UTF8);
                var first = reader.ReadLine();
                if (first is null) yield break;
                var header = JsonSerializer.Deserialize<Header>(first);
                if (header is null || header.Kind != Kind || header.Key != key) yield break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or OutOfMemoryException)
            {
                yield break;
            }
            while (true)
            {
                KeptParse? item = null;
                string? line;
                try { line = reader.ReadLine(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or InvalidDataException or OutOfMemoryException) { yield break; }
                if (line is null) yield break;
                try
                {
                    var parsed = JsonSerializer.Deserialize<KeptParse>(line);
                    if (parsed is not null && !string.IsNullOrEmpty(parsed.Word)) item = parsed;
                }
                catch (Exception exception) when (exception is JsonException or InvalidDataException
                    or OutOfMemoryException) { }
                if (item is not null) yield return item;
            }
        }
        finally
        {
            reader?.Dispose();
            zip?.Dispose();
            stream?.Dispose();
        }
    }

    /// <summary>The <c>*.jsonl.gz</c> files past their age, and then the oldest ones over the folder's size cap.</summary>
    internal static IReadOnlyList<string> Expired(string folder, DateTime utcNow)
    {
        try
        {
            if (!Directory.Exists(folder)) return [];
            var entries = new List<(string FullName, DateTime LastWriteUtc, long Length)>();
            foreach (var filePath in Directory.EnumerateFiles(folder, "*" + Extension))
            {
                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists) continue;
                    entries.Add((info.FullName, info.LastWriteTimeUtc, info.Length));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            entries.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));
            var expired = new List<string>();
            long bytes = 0;
            var keptNewest = false;
            foreach (var entry in entries)
            {
                if (utcNow - entry.LastWriteUtc > MaxAge)
                {
                    expired.Add(entry.FullName);
                    continue;
                }
                bytes += entry.Length;
                // Keep the single newest in-age file even if it alone exceeds MaxBytes.
                if (keptNewest && bytes > MaxBytes) expired.Add(entry.FullName);
                else keptNewest = true;
            }
            return expired;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
    }

    private static void DeleteExpired(string folder, DateTime utcNow)
    {
        foreach (var old in Expired(folder, utcNow))
        {
            try { File.Delete(old); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Dictionary<int, (string Word, WordOutcome Outcome, int ElapsedMs, long? ParserWork)> ReadTsvRows(
        string path)
    {
        var rows = new Dictionary<int, (string Word, WordOutcome Outcome, int ElapsedMs, long? ParserWork)>();
        var parser = new BatchTsvParser.HeaderAwareParser();
        foreach (var line in TerminatedLines(path))
        {
            try
            {
                if (parser.ParseLine(line) is { } row)
                    rows[row.Index] = (row.Word, row.Outcome, row.ElapsedMs, row.ParserWork);
            }
            catch (InvalidOperationException) { }
        }
        return rows;
    }

    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < 3 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Yield();
            }
        }
    }

    // A killed parser can leave its last line half written; stream so large runs do not spike memory.
    private static IEnumerable<string> TerminatedLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var line = new StringBuilder();
        while (true)
        {
            var ch = reader.Read();
            if (ch < 0) yield break;
            if (ch == '\n')
            {
                if (line.Length > 0 && line[^1] == '\r') line.Length--;
                if (line.Length > 0) yield return line.ToString();
                line.Clear();
                continue;
            }
            line.Append((char)ch);
        }
    }
}
