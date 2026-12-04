using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>The parse index could not be built: <c>pangloss batch</c> failed, or what it wrote is malformed.</summary>
internal sealed class RealizesIndexException(string message) : Exception(message);

/// <summary>How the grammar answered one word of the index.</summary>
internal enum IndexedStatus
{
    /// <summary>The parse finished; the word has the analyses listed, possibly none.</summary>
    Ok,

    /// <summary>The parse stopped at the work limit, so analyses may be missing.</summary>
    Capped,

    /// <summary>The parse stopped at the word timeout, so analyses may be missing.</summary>
    TimedOut,

    /// <summary>The grammar's characters cannot segment the word.</summary>
    Unsegmentable,

    /// <summary>The batch wrote no answer for the word.</summary>
    Failed,
}

/// <summary>The typed reasons a morph has no piece, and the codes of the reasons a variant set is incomplete.</summary>
internal static class RealizesReasons
{
    public const string SpansNull = "morph_spans_null";
    public const string SpansAbsent = "morph_spans_absent";
    public const string MorphNotInSpans = "morph_not_in_spans";
    public const string SurfaceDiffers = "surface_differs_from_word";
    public const string TilingBroken = "spans_do_not_tile_surface";
    public const string NoSegmentLeft = "no_segment_left";
    public const string Inconsistent = "inconsistent";
    public const string ParseStopped = "parse_stopped";
    public const string Unsegmentable = "unsegmentable";
    public const string ParseFailed = "parse_failed";
    public const string PieceUnplaced = "piece_unplaced";
    public const string PieceInconsistent = "piece_inconsistent";
    public const string AllomorphNotGenerated = "allomorph_not_generated";
    public const string ContextCap = "context_cap";
    public const string ContextCombinationsUntested = "context_combinations_untested";
    public const string EdgeNotTested = "edge_not_tested";
    public const string EffectsPartial = "effects_partial";
    public const string FormPartial = "form_partial";
    public const string MayBeUnrealised = "may_be_unrealised";
    public const string MorphologicalProcess = "morphological_process";
    public const string NoGeneratedSurface = "no_generated_surface";
    public const string NoLexicon = "no_lexicon";
    public const string PieceUnknown = "piece_unknown";
    public const string RuleInteraction = "rule_interaction";
    public const string TemplateNotWalked = "template_not_walked";
    public const string Uncovered = "uncovered";
    public const string UnwrittenVariant = "unwritten_variant";
    public const string VariantsCapped = "variants_capped";
}

/// <summary>One run of surface text a morph occupies: where it starts in the analysis's surface (UTF-16 index) and its text, as PanGloss gives it.</summary>
internal readonly record struct IndexedRun(int Start, string Text);

/// <summary>
/// One morph of an indexed analysis, named by its form and analysis (MSA) ids as <c>pangloss batch</c> reports them, and where it sits on the
/// surface. <paramref name="Runs"/> is null when PanGloss could place no sound span, and <paramref name="Reason"/> then names why.
/// <paramref name="Entry"/> and <paramref name="Signature"/> are the seam for a PanGloss batch that names the entry and the signature itself; the
/// reader does not fill them today and the cache does not keep them, and readings queries prefer them over the project lexicon when set.
/// </summary>
internal sealed record IndexedMorph(string Form, string Msa, IReadOnlyList<IndexedRun>? Runs = null, string? Reason = null, string? InflType = null,
    string? Entry = null, string? Signature = null);

/// <summary>
/// One reading of a word. <paramref name="Surface"/> is the NFD lower-case surface its spans index; <paramref name="Problem"/> is null when
/// the morph and unattributed runs tile that surface and the surface is the word, else the typed reason the spans cannot be trusted.
/// </summary>
internal sealed record IndexedAnalysis(IReadOnlyList<IndexedMorph> Morphs, string Surface = "", string? Problem = null, string? Signature = null);

/// <summary>One word's answer in the index.</summary>
internal sealed record IndexedWord(IndexedStatus Status, IReadOnlyList<IndexedAnalysis> Analyses);

/// <summary>
/// Every word type of a corpus parsed once by <c>pangloss batch --analyses --morph-spans</c>: for each word, the morphs of each analysis
/// with the surface text each occupies, and whether the parse finished. A morpheme's piece is read from here; nothing is traced.
/// </summary>
internal sealed class RealizesParseIndex
{
    /// <summary>The format tag; a file with another header is not read, so an index of an older format is rebuilt, never misread.</summary>
    internal const string Header = "motif-realizes-parse-index/v3";

    /// <summary>The cache file suffix for this format, so older formats are never opened under the same key.</summary>
    internal const string FileTag = "v3";

    public RealizesParseIndex(IReadOnlyDictionary<string, IndexedWord> words) => Words = words;

    /// <summary>
    /// Every reading of a word, with its ordered morphs (form id, analysis id, inflection type and surface runs), and the parse state
    /// (<see cref="IndexedWord.Status"/>: finished, capped, timed out, unsegmentable or no answer); null for a word the index was not built for.
    /// The batch names no entry, so a morph's entry is not here. <c>realizes</c> is one consumer.
    /// </summary>
    public IndexedWord? Get(string word) => Words.GetValueOrDefault(word);

    /// <summary>The answer for each word type.</summary>
    public IReadOnlyDictionary<string, IndexedWord> Words { get; }

    /// <summary>Reads the <c>pangloss.parse-analysis</c> version 1 lines <c>pangloss batch --analyses --morph-spans</c> wrote; a word with no line is <see cref="IndexedStatus.Failed"/>.</summary>
    public static RealizesParseIndex FromBatch(string analysesPath, IEnumerable<string> words)
    {
        var read = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        var number = 0;
        foreach (var line in File.ReadLines(analysesPath))
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                if (row.GetProperty("schema").GetString() != PanGlossInterfaceVersions.ParseAnalysisSchemaId ||
                    row.GetProperty("schemaVersion").GetInt32() != PanGlossInterfaceVersions.ParseAnalysisSchemaVersion)
                    throw new InvalidOperationException(
                        $"its schema is not {PanGlossInterfaceVersions.ParseAnalysisSchemaId} version {PanGlossInterfaceVersions.ParseAnalysisSchemaVersion}");
                var word = row.GetProperty("word").GetString() ?? throw new KeyNotFoundException("word");
                var status = Flag(row, "invalidShape") ? IndexedStatus.Unsegmentable : Flag(row, "timedOut") ? IndexedStatus.TimedOut
                    : Flag(row, "capped") ? IndexedStatus.Capped : IndexedStatus.Ok;
                var analyses = new List<IndexedAnalysis>();
                if (row.TryGetProperty("analyses", out var listed) && listed.ValueKind == JsonValueKind.Array)
                    foreach (var analysis in listed.EnumerateArray()) analyses.Add(ReadAnalysis(word, analysis));
                read[word] = new IndexedWord(status, analyses);
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                throw new RealizesIndexException($"line {number} of the analyses pangloss batch wrote is malformed ({exception.Message}).");
            }
        }
        var all = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        foreach (var word in words) all[word] = read.GetValueOrDefault(word) ?? new IndexedWord(IndexedStatus.Failed, []);
        return new RealizesParseIndex(all);
    }


    private static IndexedAnalysis ReadAnalysis(string word, JsonElement analysis)
    {
        var morphs = analysis.GetProperty("morphs").EnumerateArray().ToList();
        if (!analysis.TryGetProperty("morphSpans", out var spans) || spans.ValueKind != JsonValueKind.Object)
        {
            var why = spans.ValueKind == JsonValueKind.Null ? RealizesReasons.SpansNull : RealizesReasons.SpansAbsent;
            return new IndexedAnalysis([.. morphs.Select(morph => new IndexedMorph(Text(morph, "form"), Text(morph, "msa"), null, why, Infl(morph)))]);
        }
        var surface = spans.GetProperty("surface").GetString() ?? "";
        var bytes = Encoding.UTF8.GetBytes(surface);
        int CharIndex(int offset) => Encoding.UTF8.GetString(bytes, 0, offset).Length;
        var covered = new List<(int Start, int End, string Text)>();
        void Cover(JsonElement run)
        {
            var offsets = run.GetProperty("offsets");
            var text = run.GetProperty("text").GetString() ?? "";
            covered.Add((offsets[0].GetInt32(), offsets[1].GetInt32(), text));
        }
        var runsOf = new Dictionary<int, (List<IndexedRun>? Runs, string? Reason)>();
        foreach (var morpheme in spans.GetProperty("morphemes").EnumerateArray())
        {
            var item = morpheme.GetProperty("item").GetInt32();
            var list = morpheme.GetProperty("spans");
            if (list.ValueKind != JsonValueKind.Array)
            {
                var reason = morpheme.TryGetProperty("reason", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString()! : RealizesReasons.SpansNull;
                runsOf[item] = (null, reason);
                continue;
            }
            var runs = new List<IndexedRun>();
            foreach (var run in list.EnumerateArray())
            {
                Cover(run);
                runs.Add(new IndexedRun(CharIndex(run.GetProperty("offsets")[0].GetInt32()), run.GetProperty("text").GetString() ?? ""));
            }
            runsOf[item] = (runs, null);
        }
        var unattributedNull = false;
        if (spans.TryGetProperty("unattributed", out var unattributed) && unattributed.ValueKind == JsonValueKind.Array)
            foreach (var run in unattributed.EnumerateArray())
                if (run.GetProperty("offsets").ValueKind == JsonValueKind.Array) Cover(run); else unattributedNull = true;
        var problem = Tiles(covered, bytes, surface, unattributedNull) ? null : RealizesReasons.TilingBroken;
        if (problem is null && !string.Equals(surface, word.Normalize(NormalizationForm.FormD).ToLowerInvariant(), StringComparison.Ordinal))
            problem = RealizesReasons.SurfaceDiffers;
        return new IndexedAnalysis([.. morphs.Select((morph, at) =>
        {
            var (runs, reason) = runsOf.GetValueOrDefault(at, (null, RealizesReasons.MorphNotInSpans));
            return new IndexedMorph(Text(morph, "form"), Text(morph, "msa"), runs, runs is null ? reason : null, Infl(morph));
        })], surface, problem);
    }

    // The runs, in order, must leave no gap or overlap from the first byte to the last and spell the surface.
    private static bool Tiles(List<(int Start, int End, string Text)> covered, byte[] bytes, string surface, bool unattributedNull)
    {
        if (unattributedNull) return false;
        var at = 0;
        var spelled = new StringBuilder();
        foreach (var (start, end, text) in covered.OrderBy(run => run.Start).ThenBy(run => run.End))
        {
            if (start != at || end < start || end > bytes.Length) return false;
            if (!string.Equals(text, Encoding.UTF8.GetString(bytes, start, end - start), StringComparison.Ordinal)) return false;
            spelled.Append(text);
            at = end;
        }
        return at == bytes.Length && spelled.ToString() == surface;
    }

    private static string? Infl(JsonElement morph) =>
        morph.TryGetProperty("inflType", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement morph, string name) =>
        morph.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    /// <summary>Writes the index as gzip text: the header, then one JSON line per word.</summary>
    public void Write(Stream destination)
    {
        using var zip = new GZipStream(destination, CompressionLevel.Fastest, leaveOpen: true);
        using var writer = new StreamWriter(zip, new UTF8Encoding(false)) { NewLine = "\n" };
        writer.WriteLine(Header);
        foreach (var (word, entry) in Words)
        {
            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteString("w", word);
                json.WriteNumber("s", (int)entry.Status);
                json.WriteStartArray("a");
                foreach (var analysis in entry.Analyses)
                {
                    json.WriteStartObject();
                    json.WriteString("u", analysis.Surface);
                    if (analysis.Problem is not null) json.WriteString("p", analysis.Problem);
                    json.WriteStartArray("m");
                    foreach (var morph in analysis.Morphs)
                    {
                        json.WriteStartObject();
                        json.WriteString("f", morph.Form);
                        json.WriteString("i", morph.Msa);
                        if (morph.InflType is not null) json.WriteString("t", morph.InflType);
                        if (morph.Runs is null) json.WriteString("x", morph.Reason ?? RealizesReasons.SpansNull);
                        else
                        {
                            json.WriteStartArray("r");
                            foreach (var run in morph.Runs)
                            {
                                json.WriteStartArray();
                                json.WriteNumberValue(run.Start);
                                json.WriteStringValue(run.Text);
                                json.WriteEndArray();
                            }
                            json.WriteEndArray();
                        }
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            writer.WriteLine(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
    }

    /// <summary>Reads an index written by <see cref="Write"/>; null when the stream is not one of this format.</summary>
    public static RealizesParseIndex? Read(Stream source)
    {
        using var zip = new GZipStream(source, CompressionMode.Decompress);
        using var reader = new StreamReader(zip, Encoding.UTF8);
        if (reader.ReadLine() != Header) return null;
        var words = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        try
        {
            while (reader.ReadLine() is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                var analyses = new List<IndexedAnalysis>();
                foreach (var analysis in row.GetProperty("a").EnumerateArray())
                {
                    var morphs = new List<IndexedMorph>();
                    foreach (var morph in analysis.GetProperty("m").EnumerateArray())
                    {
                        List<IndexedRun>? runs = null;
                        if (morph.TryGetProperty("r", out var listed))
                            runs = [.. listed.EnumerateArray().Select(run => new IndexedRun(run[0].GetInt32(), run[1].GetString() ?? ""))];
                        morphs.Add(new IndexedMorph(morph.GetProperty("f").GetString() ?? "", morph.GetProperty("i").GetString() ?? "", runs,
                            runs is null && morph.TryGetProperty("x", out var reason) ? reason.GetString() : null,
                            morph.TryGetProperty("t", out var infl) ? infl.GetString() : null));
                    }
                    analyses.Add(new IndexedAnalysis(morphs, analysis.GetProperty("u").GetString() ?? "",
                        analysis.TryGetProperty("p", out var problem) ? problem.GetString() : null));
                }
                var status = row.GetProperty("s").GetInt32();
                if (!Enum.IsDefined((IndexedStatus)status)) return null;
                words[row.GetProperty("w").GetString() ?? throw new KeyNotFoundException("w")] = new IndexedWord((IndexedStatus)status, analyses);
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or FormatException)
        {
            return null;
        }
        return new RealizesParseIndex(words);
    }
}

/// <summary>Runs <c>pangloss batch --analyses</c> over a word list; a test replays a recording instead.</summary>
internal interface IRealizesIndexBuilder
{
    /// <summary>What a cached index depends on beyond the grammar and the words: the parser build.</summary>
    string Identity { get; }

    /// <summary>False for a builder that must never run, such as a Guide render's: a missing index is then refused, not built.</summary>
    bool CanBuild => true;

    /// <summary>
    /// Parses <paramref name="words"/> with the grammar and returns the path of the <c>--analyses</c> file; the caller deletes the folder around it.
    /// <paramref name="progress"/> hears (words done, words total) while the parse runs, for a builder that can tell.
    /// </summary>
    string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken);
}

/// <summary>The real builder: one <c>pangloss batch</c> child process with a few threads.</summary>
internal sealed class PanGlossIndexBuilder(string executable) : IRealizesIndexBuilder
{
    private const int WordTimeoutMs = 30000;

    public string Identity { get; } = BatchInvocationEvidence.DigestFile(executable);

    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
    {
        RequireMorphSpans(Describe(cancellationToken));
        SweepAbandoned(Path.GetTempPath());
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"{WorkFolderPrefix}{Environment.ProcessId}-{Guid.NewGuid():N}")).FullName;
        var wordsPath = Path.Combine(folder, "words.txt");
        var analyses = Path.Combine(folder, "analyses.jsonl");
        File.WriteAllLines(wordsPath, words);
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[]
                 {
                     "batch", grammarPath, wordsPath, "--out", Path.Combine(folder, "out.tsv"), "--word-timeout-ms", WordTimeoutMs.ToString(),
                     "--threads", Math.Clamp(Environment.ProcessorCount / 2, 1, 4).ToString(), "--analyses", analyses, "--morph-spans",
                 })
            start.ArgumentList.Add(argument);
        var kept = false;
        try
        {
            // The containment every PanGloss child has: it dies with this process, however that stops.
            PanGlossContainmentJob job;
            try { job = PanGlossContainment.CreateJob(); }
            catch (PanGlossMemoryLimitSettingException exception) { throw new RealizesIndexException(exception.Message); }
            using var containment = job;
            PanGlossChildProcess child;
            try { child = job.Start(start); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                throw new RealizesIndexException($"pangloss batch did not start: {exception.Message}");
            }
            using (child)
            {
                var errors = child.ReadStandardErrorAsync();
                _ = child.ReadStandardOutputAsync();
                using var watching = new CancellationTokenSource();
                var watcher = progress is null ? null : Task.Factory.StartNew(() => ReportProgress(Path.Combine(folder, "out.tsv"), words, progress, watching.Token),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                try { child.WaitForExitAsync(cancellationToken).GetAwaiter().GetResult(); }
                catch (OperationCanceledException)
                {
                    job.Terminate(child);
                    throw;
                }
                finally
                {
                    watching.Cancel();
                    watcher?.GetAwaiter().GetResult();
                }
                if (child.ExitCode != 0 || !File.Exists(analyses))
                    throw new RealizesIndexException($"pangloss batch exited {child.ExitCode} and wrote no analyses. " + Tail(errors.GetAwaiter().GetResult()));
            }
            kept = true;
            return analyses;
        }
        finally
        {
            if (!kept) TryDelete(folder);
        }
    }

    /// <summary>The start of a build's work folder name, followed by the owning process id.</summary>
    internal const string WorkFolderPrefix = "motif-realizes-index-";

    /// <summary>Deletes the work folders of builds whose process is gone (killed before it could clean up).</summary>
    internal static void SweepAbandoned(string root)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories(WorkFolderPrefix + "*"))
            {
                var rest = folder.Name[WorkFolderPrefix.Length..];
                var dash = rest.IndexOf('-');
                if (dash > 0 && int.TryParse(rest[..dash], out var owner) && !BuildLock.IsAlive(owner)) TryDelete(folder.FullName);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The flag a parser's <c>batch</c> must list for the index to carry surface spans; PanGloss v0.34.0 added it.</summary>
    internal const string MorphSpansFlag = "--morph-spans";

    /// <summary>Throws the typed refusal when the <c>--describe</c> document does not list <c>batch --morph-spans</c>.</summary>
    internal static void RequireMorphSpans(string? describeJson)
    {
        var listed = false;
        try
        {
            if (describeJson is not null)
            {
                using var document = JsonDocument.Parse(describeJson);
                if (document.RootElement.TryGetProperty("commands", out var commands) && commands.ValueKind == JsonValueKind.Array)
                    foreach (var command in commands.EnumerateArray())
                        if (command.TryGetProperty("name", out var name) && name.GetString() == "batch" && command.TryGetProperty("flags", out var flags) &&
                            flags.ValueKind == JsonValueKind.Array)
                            listed = flags.EnumerateArray().Any(flag => flag.TryGetProperty("name", out var flagName) && flagName.GetString() == MorphSpansFlag);
            }
        }
        catch (JsonException) { }
        if (!listed)
            throw new RealizesIndexException("needs-pangloss-v0.34.0: this PanGloss does not list `batch --morph-spans`, which realizes needs to read each morpheme's " +
                "surface piece from the corpus parse. Use the PanGloss release Motif pins (v0.34.0 or later).");
    }

    private string? Describe(CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable, "--describe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            process.StandardError.ReadToEndAsync(CancellationToken.None);
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    // Counts the finished rows once a second and republishes them as the heartbeat.
    private static void ReportProgress(string path, IReadOnlyList<string> words, Action<int, int> progress, CancellationToken stop)
    {
        var reader = new BatchProgressReader(words);
        do
        {
            // Republished even when no word finished, so a slow word is not a silent holder.
            var done = reader.Read(path)?.Completed ?? 0;
            try { progress(done, words.Count); } catch (Exception) { }
        }
        while (!stop.WaitHandle.WaitOne(1000));
    }

    private static string Tail(string text) => text.Length <= 400 ? text.Trim() : "..." + text[^400..].Trim();

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The parse index of a corpus, kept under the user's Motif folder and keyed by the grammar's bytes, the corpus's word types and
/// the parser build, so it is rebuilt exactly when one of them changes.
/// </summary>
internal static class RealizesParseIndexCache
{
    /// <summary>Where the indexes are kept.</summary>
    public static string DefaultRoot => Path.Combine(UserDataHome.Path, "SIL", "Motif", "cache", "realizes-parse-index");

    /// <summary>The file name for one grammar, word list and parser build.</summary>
    public static string KeyFor(string grammarPath, IEnumerable<string> words, string parserIdentity)
    {
        var grammar = Bare(BatchInvocationEvidence.DigestSource(grammarPath));
        var corpus = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", words.OrderBy(word => word, StringComparer.Ordinal)))));
        return $"{grammar[..16]}-{corpus[..16]}-{Bare(parserIdentity)[..16]}.{RealizesParseIndex.FileTag}.gz";
    }

    /// <summary>How many parse indexes of live projects stay under the cache folder; the newest by modified time.</summary>
    internal const int KeepIndexes = 8;

    /// <summary>How many parse indexes of scratch copies stay in the <see cref="ScratchFolder"/> beside them; the newest by modified time.</summary>
    internal const int KeepScratchIndexes = 4;

    /// <summary>The folder under a cache root that holds the indexes of scratch copies, so they are pruned against their own cap and never evict a live project's.</summary>
    internal const string ScratchFolder = "scratch";

    /// <summary>
    /// The folders whose contents are scratch copies: the system temporary folder, where Trial and the lanes make private copies,
    /// and the Trial scratch root when it is relocated. A grammar read from under one has a throwaway index.
    /// </summary>
    internal static IReadOnlyList<string> ScratchRoots => [Path.GetTempPath(), SIL.Motif.Worker.Jobs.TrialScratchPath.Root];

    /// <summary>True when <paramref name="grammarPath"/> lies under a scratch root.</summary>
    internal static bool IsScratch(string grammarPath)
    {
        var full = Path.GetFullPath(grammarPath);
        return ScratchRoots.Any(root => full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    /// <summary>The folder an index is kept in under <paramref name="root"/>; each folder has its own cap, so the total is the two caps together.</summary>
    internal static string FolderFor(string root, bool scratch) => scratch ? Path.Combine(root, ScratchFolder) : root;

    /// <summary>Deletes the oldest-used indexes past <paramref name="keep"/> and stale temporary, lock and holder files; each delete is its own best effort.</summary>
    internal static void Prune(string root, string written, Action<FileInfo>? delete = null, int keep = KeepIndexes)
    {
        delete ??= file => file.Delete();
        void Try(FileInfo file)
        {
            try { delete(file); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            var directory = new DirectoryInfo(root);
            foreach (var old in directory.EnumerateFiles("*.gz").Where(file => file.FullName != written)
                         .OrderByDescending(file => file.LastWriteTimeUtc).Skip(keep - 1).ToList())
                Try(old);
            var stale = DateTime.UtcNow.AddDays(-1);
            foreach (var orphan in directory.EnumerateFiles("*.tmp").Concat(directory.EnumerateFiles("*.lock")).Concat(directory.EnumerateFiles("*.holder")).Concat(directory.EnumerateFiles("*.wait.*")).Where(file => file.LastWriteTimeUtc < stale).ToList())
                // Old is not free: deleting a held lock would let a second build start.
                if (orphan.Extension != ".lock" || BuildLock.IsFree(orphan.FullName)) Try(orphan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A word that timed out or got no answer depends on the machine's load, not on the grammar and corpus the key names, so an index
    /// holding one is used for this query and not kept. A capped word is deterministic and is kept.
    /// </summary>
    internal static bool IsTransient(RealizesParseIndex index) =>
        index.Words.Values.Any(word => word.Status is IndexedStatus.TimedOut or IndexedStatus.Failed);

    private static RealizesParseIndex? TryRead(string path, Action<string> notice)
    {
        if (!File.Exists(path)) return null;
        string? why = null;
        try
        {
            using var stream = File.OpenRead(path);
            if (RealizesParseIndex.Read(stream) is { } cached)
            {
                // A hit counts as a use, so the files kept are the most recently used.
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                return cached;
            }
            why = "it is not a parse index";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or FormatException or UnauthorizedAccessException)
        {
            why = exception.Message;
        }
        notice($"discarding the cached parse index {Path.GetFileName(path)} ({why}); rebuilding it");
        try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>The refusal for an index that is not built where a build is not allowed.</summary>
    internal static SIL.Motif.Contract.Commands.Refusal ColdRefusal(string path) =>
        new(SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexCold, SIL.Motif.Contract.Responses.FailureReason.Refused,
            "parse index not built: this query reads the parse of the corpus, and a render never builds one.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["index"] = Path.GetFileName(path) });

    /// <summary>The one file, directly under the cache root, that holds the seconds per word type of the last build here.</summary>
    internal const string BuildRateFile = "build-rate";

    /// <summary>A build of fewer word types than this is dominated by start-up and does not set the rate.</summary>
    internal const int MinTypesForRate = 200;

    /// <summary>What the last build here predicts for <paramref name="types"/> word types; no number when no build has been measured.</summary>
    internal static string EstimateText(string rateFile, int types)
    {
        try
        {
            if (File.Exists(rateFile) && double.TryParse(File.ReadAllText(rateFile).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var perType) && double.IsFinite(perType) && perType > 0)
            {
                var total = perType * types;
                return $"about {(total < 90 ? $"{total:N0} s" : $"{total / 60:N1} min")} by the last build on this machine ({perType * 1000:N1} ms per word type); it varies with the grammar and the load";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return "no estimate: no build has been measured on this machine yet, and the time depends on the grammar";
    }

    private static void RecordRate(string rateFile, double seconds, int types)
    {
        if (types < MinTypesForRate || !double.IsFinite(seconds) || seconds <= 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(rateFile)!);
            var temporary = rateFile + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, (seconds / types).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            try { File.Move(temporary, rateFile, true); }
            catch { try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } throw; }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Bare(string digest) => digest[(digest.IndexOf(':') + 1)..];

    /// <summary>The cached index when one exists for this grammar, word list and parser build; null otherwise, and nothing is built.</summary>
    public static RealizesParseIndex? TryLoad(string root, string grammarPath, IReadOnlyList<string> words, string parserIdentity, bool scratch)
    {
        var path = Path.Combine(FolderFor(root, scratch), KeyFor(grammarPath, words, parserIdentity));
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return RealizesParseIndex.Read(stream);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException) { return null; }
    }

    /// <summary>
    /// The cached index, or one built now; <paramref name="notice"/> hears before a slow build starts and, while another query holds the
    /// build, who holds it, how far it is and where this query stands. <paramref name="project"/> names the project for that notice;
    /// <paramref name="scratch"/> keeps the index in the scratch tier, which has its own cap and never evicts a live project's index.
    /// </summary>
    public static (RealizesParseIndex Index, bool Built, double Seconds) GetOrBuild(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, Action<string> notice, CancellationToken cancellationToken, string? project = null, bool scratch = false, BuildWaiting? waiting = null)
    {
        var clock = Stopwatch.StartNew();
        var rateFile = Path.Combine(root, BuildRateFile);
        root = FolderFor(root, scratch);
        var path = Path.Combine(root, KeyFor(grammarPath, words, builder.Identity));
        if (TryRead(path, notice) is { } hit) return (hit, false, Math.Round(clock.Elapsed.TotalSeconds, 1));
        if (!builder.CanBuild) throw new SIL.Motif.Contract.Query.QueryRefusalException(ColdRefusal(path));
        Directory.CreateDirectory(root);
        using var buildLock = BuildLock.Acquire(path, grammarPath, project, words.Count, notice, waiting ?? BuildWaiting.Default, cancellationToken);
        // The process that held the lock may have written the index while this one waited.
        if (buildLock is not null && TryRead(path, notice) is { } built) return (built, false, Math.Round(clock.Elapsed.TotalSeconds, 1));
        notice($"building parse index for {words.Count} word types (one-off per grammar, corpus and PanGloss build); {EstimateText(rateFile, words.Count)}");
        var buildClock = Stopwatch.StartNew();
        // Only the holder has a PanGloss child, bound to the holder's process; a waiter has none and kills nothing.
        var analyses = builder.Build(grammarPath, words, buildLock is null ? null : buildLock.Progress, cancellationToken);
        RecordRate(rateFile, buildClock.Elapsed.TotalSeconds, words.Count);
        try
        {
            var index = RealizesParseIndex.FromBatch(analyses, words);
            if (IsTransient(index))
            {
                notice("not keeping this parse index: some words timed out or got no answer, which can pass on a quieter machine; the next query parses again");
                return (index, true, Math.Round(clock.Elapsed.TotalSeconds, 1));
            }
            var temporary = path + "." + Environment.ProcessId + ".tmp";
            using (var stream = File.Create(temporary)) index.Write(stream);
            File.Move(temporary, path, true);
            Prune(root, path, keep: scratch ? KeepScratchIndexes : KeepIndexes);
            return (index, true, Math.Round(clock.Elapsed.TotalSeconds, 1));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(analyses)!, true); } catch (IOException) { }
        }
    }
}

/// <summary>
/// The right to build one parse index: an OS-held lock beside it, so a dead holder frees it by dying, and a small holder file that says
/// who has it, how far it is, and who waits. The waiter reads the holder file to tell its user what it waits for.
/// </summary>
internal sealed record BuildWaiting(TimeSpan NoticeEvery, TimeSpan PollEvery, bool NoWait = false)
{
    /// <summary>A notice every 30 s, the lock tried twice a second.</summary>
    public static BuildWaiting Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
}

internal sealed class BuildLock : IDisposable
{
    private readonly FileStream _lock;
    private readonly string _holderPath;
    private readonly Holder _holder;
    private DateTime _lastWrite = DateTime.MinValue;

    private BuildLock(FileStream lockStream, string holderPath, Holder holder)
    {
        _lock = lockStream;
        _holderPath = holderPath;
        _holder = holder;
    }

    /// <summary>What a holder publishes to the queries that wait for it.</summary>
    internal sealed record Holder(int Pid, string Command, string? Project, string Grammar, DateTime StartedAt, int Done, int Total, DateTime ReportedAt);

    /// <summary>Records how far the build is, at most about every two seconds.</summary>
    public void Progress(int done, int total)
    {
        if (done < total && DateTime.UtcNow - _lastWrite < TimeSpan.FromSeconds(2)) return;
        Publish(_holder with { Done = done, Total = total, ReportedAt = DateTime.UtcNow });
    }

    private void Publish(Holder holder)
    {
        _lastWrite = DateTime.UtcNow;
        try
        {
            var temporary = _holderPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(holder));
            File.Move(temporary, _holderPath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Waits for the lock for as long as it takes, or not at all when told not to wait; the caller's token ends the wait. A holder that died freed the OS lock, so it is taken
    /// over, and the notice says so. Null when the folder will not let a lock file be made, and the build then goes ahead without one.
    /// </summary>
    public static BuildLock? Acquire(string indexPath, string grammarPath, string? project, int total, Action<string> notice, BuildWaiting waiting,
        CancellationToken cancellationToken)
    {
        var lockPath = indexPath + ".lock";
        var holderPath = indexPath + ".holder";
        var ticket = indexPath + ".wait." + Environment.ProcessId;
        var nextNotice = DateTime.MinValue;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var previous = ReadHolder(holderPath);
                    if (previous is not null && previous.Pid != Environment.ProcessId && !IsAlive(previous))
                        notice($"taking over the parse index build: pid {previous.Pid} ({previous.Command}) held it and is gone");
                    var holder = new Holder(Environment.ProcessId, Command(), project, grammarPath, DateTime.UtcNow, 0, total, DateTime.UtcNow);
                    var acquired = new BuildLock(stream, holderPath, holder);
                    acquired.Publish(holder);
                    return acquired;
                }
                catch (IOException exception) when (IsLockHeld(exception))
                {
                    var seen = ReadLiveHolder(holderPath);
                    if (waiting.NoWait) throw Busy("another query is building this parse index and --no-wait was given", seen, indexPath);
                    if (!File.Exists(ticket)) { try { File.WriteAllText(ticket, ""); } catch (Exception write) when (write is IOException or UnauthorizedAccessException) { } }
                    if (DateTime.UtcNow >= nextNotice)
                    {
                        notice(WaitingNotice(ReadLiveHolder(holderPath), indexPath));
                        nextNotice = DateTime.UtcNow + waiting.NoticeEvery;
                    }
                    Thread.Sleep(waiting.PollEvery);
                }
                catch (IOException exception)
                {
                    throw new RealizesIndexException($"the parse index lock {Path.GetFileName(lockPath)} could not be taken: {exception.Message}");
                }
                catch (UnauthorizedAccessException) { return null; }
            }
        }
        finally
        {
            try { File.Delete(ticket); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static SIL.Motif.Contract.Query.QueryRefusalException Busy(string reason, Holder? holder, string indexPath) =>
        new(new SIL.Motif.Contract.Commands.Refusal(SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy, SIL.Motif.Contract.Responses.FailureReason.Refused,
            reason + ": " + HolderText(holder),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["index"] = Path.GetFileName(indexPath) }));

    private static string HolderText(Holder? holder)
    {
        if (holder is null) return "the holder has not said who it is";
        var project = holder.Project is null ? "" : $", project {holder.Project}";
        var progress = holder.Total > 0
            ? $"{holder.Done} of {holder.Total} word types parsed, last reported {(DateTime.UtcNow - holder.ReportedAt).TotalSeconds:0} s ago"
            : "progress not reported yet";
        return $"pid {holder.Pid} ({holder.Command}){project}, started {holder.StartedAt:u}, running {(DateTime.UtcNow - holder.StartedAt):d\\.hh\\:mm\\:ss}, {progress}";
    }

    internal static string WaitingNotice(Holder? holder, string indexPath)
    {
        var (position, waiting) = Queue(indexPath);
        var place = $"you are waiting {position} of {waiting}";
        if (holder is null) return $"another query is building this parse index; waiting for it ({place})";
        return $"another query is building this parse index; waiting for it: {HolderText(holder)}; {place}";
    }

    // Tickets are informational: the OS lock decides who builds next, but the earliest ticket is the one to expect.
    private static (int Position, int Waiting) Queue(string indexPath)
    {
        var directory = Path.GetDirectoryName(indexPath)!;
        var mine = Path.GetFileName(indexPath) + ".wait." + Environment.ProcessId;
        var live = new List<(DateTime Created, int Pid)>();
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(Path.GetFileName(indexPath) + ".wait.*"))
            {
                if (!int.TryParse(file.Name[(file.Name.LastIndexOf('.') + 1)..], out var pid)) continue;
                if (file.Name != mine && !IsAlive(pid)) { try { file.Delete(); } catch (IOException) { } continue; }
                live.Add((file.CreationTimeUtc, pid));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        live.Sort();
        var at = live.FindIndex(entry => entry.Pid == Environment.ProcessId);
        return (at < 0 ? live.Count + 1 : at + 1, Math.Max(live.Count, at < 0 ? live.Count + 1 : 1));
    }

    private static string Command()
    {
        var command = Environment.CommandLine;
        return command.Length <= 160 ? command : command[..160] + "...";
    }

    private static Holder? ReadHolder(string path)
    {
        try { return JsonSerializer.Deserialize<Holder>(File.ReadAllText(path)); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    // A crashed holder's file names a process that is gone: it says nothing.
    private static Holder? ReadLiveHolder(string path) => ReadHolder(path) is { } holder && IsAlive(holder) ? holder : null;

    private static bool IsAlive(Holder holder) => IsAlive(holder.Pid);

    internal static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// True for the error a lock held by another process gives: a sharing or lock violation on Windows (32, 33), the would-block
    /// error from flock on Unix. Any other failure (a missing folder, a read-only one, a full disk) is not a wait.
    /// </summary>
    internal static bool IsLockHeld(IOException exception) =>
        OperatingSystem.IsWindows() ? (exception.HResult & 0xFFFF) is 32 or 33 : exception.HResult is 11 or 35;

    /// <summary>True when nobody holds the lock file, so it may be deleted.</summary>
    internal static bool IsFree(string lockPath)
    {
        try
        {
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return true;
        }
        catch (IOException exception) when (IsLockHeld(exception)) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Says the build is over, then releases the lock.</summary>
    public void Dispose()
    {
        try { File.Delete(_holderPath); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        _lock.Dispose();
    }
}

/// <summary>A builder wrapper that cannot build, so a block with a cold index gets a refusal in place of a wait.</summary>
internal sealed class NoBuildIndexBuilder(Func<IRealizesIndexBuilder> inner) : IRealizesIndexBuilder
{
    public string Identity => inner().Identity;

    public bool CanBuild => false;

    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A render never builds a parse index.");
}
