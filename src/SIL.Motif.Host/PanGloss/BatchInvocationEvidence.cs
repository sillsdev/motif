using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Observed input and artifact bytes for one completed batch invocation.</summary>
public sealed record BatchInvocationEvidence(
    string InvocationId,
    string? SourcePath,
    string SourceBytesSha256,
    string ExecutableBytesSha256,
    string? WordsPath,
    string WordsSha256,
    string? TsvPath,
    string TsvSha256,
    string? StandardErrorPath,
    string StandardErrorSha256,
    int? PerWordTimeoutMs,
    ParserWorkLimit PerWordParserWorkLimit,
    int Threads)
{
    /// <summary>The words and seconds the second passes of these invocations took, or null when none ran.</summary>
    public static (int Words, double Seconds)? SecondPassOf(IEnumerable<BatchInvocationEvidence?> invocations)
    {
        var words = 0;
        var seconds = 0.0;
        foreach (var invocation in invocations.OfType<BatchInvocationEvidence>().DistinctBy(item => item.InvocationId))
        {
            // A retry's time includes the screen before it; the screen stands alone when it settled every word.
            if ((invocation.StoppedWordRetry?.SecondPassSeconds ?? invocation.SecondPassScreen?.Seconds) is not { } took)
                continue;
            seconds += took;
            words += invocation.StoppedWordRetry?.Stopped ?? invocation.SecondPassScreen!.Words;
        }
        return words == 0 ? null : (words, seconds);
    }

    internal sealed record TextSnapshot(string Text, string Sha256);
    internal sealed record BatchFileDigests(string? TsvSha256, string? AnalysesSha256);

    /// <summary>The version the executable that ran this invocation reported, or null when recorded before this existed.</summary>
    /// <remarks>
    /// With <see cref="ExecutableBytesSha256"/> this is the parser identity <c>compare</c> checks, so two
    /// Assessments made by different parsers are named as such.
    /// </remarks>
    public string? ExecutableVersion { get; init; }

    /// <summary>Where the executable that ran this invocation was; information only, never compared.</summary>
    public string? ExecutablePath { get; init; }

    public string? AnalysesPath { get; init; }
    public string? AnalysesSha256 { get; init; }

    /// <summary>The producing writing system and LDML profile when the Assessor establishes both.</summary>
    [JsonIgnore]
    public BatchInputProfile? InputProfile { get; init; }

    /// <summary>The exact imported snapshot consumed by the batch, when one was retained.</summary>
    public string? ImportedSnapshotPath { get; init; }

    /// <summary>The SHA-256 of the retained imported snapshot.</summary>
    public string? ImportedSnapshotSha256 { get; init; }

    /// <summary>The staging contract for the grammar source, or null for older evidence.</summary>
    public GrammarExportFormat? GrammarExportFormat { get; init; }

    /// <summary>Digest of the approved morphology used for correctness, when collected.</summary>
    public string? ApprovedExpectationsSha256 { get; init; }

    /// <summary>
    /// Set when words the parser stopped at the per-word time limit were run again in one serial batch under a longer limit and
    /// their rows in the retained TSV and morphology files were replaced by the retried rows; null when none were.
    /// </summary>
    public StoppedWordRetry? StoppedWordRetry { get; init; }

    /// <summary>
    /// Set when a Trial's second pass sent the words the first pass left unfinished to <c>pangloss screen</c> before it parsed
    /// them again, on exactly the grammar this invocation measured; null when no second pass screened any word.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SecondPassScreen? SecondPassScreen { get; init; }

    /// <summary>The words of this list answered by a stored parse instead of this invocation; null when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TakenOverParses? TakenOver { get; init; }

    /// <summary>The whole grammar digest PanGloss read from this invocation's source, when recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GrammarDigest { get; init; }

    /// <summary>The semantics rule under which <see cref="GrammarDigest"/> was computed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GrammarDigestSemantics { get; init; }

    /// <summary>Words reused from an earlier stopped parse of the same grammar, parser and work limit; 0 when none were.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ResumedWords { get; init; }

    /// <summary>
    /// The parser work limit a Trial's second pass ran under on this invocation: the one its re-parse recorded, else the one its
    /// screen recorded, else the one a word taken from an earlier Trial was settled under; null when no word of the list
    /// had a second pass.
    /// </summary>
    [JsonIgnore]
    public ParserWorkLimit? SecondPassWorkLimit =>
        StoppedWordRetry?.SecondPassWorkLimit ?? SecondPassScreen?.WorkLimit ?? TakenOver?.SecondPassWorkLimit;

    /// <summary>
    /// The per-word time limit of the second pass's parse, here or in the Trial a word was taken from; 0 when it had none,
    /// null when no second pass parsed a word, so that time cannot have settled one.
    /// </summary>
    [JsonIgnore]
    public int? SecondPassTimeLimitMs => StoppedWordRetry is { SecondPassWorkLimit: not null } retry
        ? retry.LimitMs : TakenOver?.SecondPassTimeLimitMs;

    /// <summary>Whether this invocation's first pass alone settled a word that took this long and this much work.</summary>
    public bool SettledByFirstPass(int? elapsedMs, long? parserWork) =>
        parserWork is { } work && PerWordParserWorkLimit.Work is { } first && work <= first &&
        (PerWordTimeoutMs is not { } limit || elapsedMs <= limit);

    /// <summary>First-pass PanGloss warnings, newline-joined or null when none were retained.</summary>
    /// <remarks>
    /// Joined rather than listed because a record's value equality is what lets one invocation be recorded once per
    /// kind and compared for agreement; a collection member would compare by reference and refuse the second write.
    /// </remarks>
    public string? GrammarWarnings { get; init; }

    /// <summary>The retained warnings from both passes in encounter order.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> GrammarWarningLines => StoppedWordRetry is { GrammarWarnings: not null } retry
        ? FirstPassGrammarWarningLines.Concat(retry.GrammarWarningLines).Distinct(StringComparer.Ordinal).ToArray()
        : FirstPassGrammarWarningLines;

    /// <summary>The retained warnings that apply to the first pass.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> FirstPassGrammarWarningLines => SplitWarnings(GrammarWarnings);

    internal static string[] SplitWarnings(string? warnings) => string.IsNullOrEmpty(warnings)
        ? []
        : warnings.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string? ExtractWarnings(string stderr)
    {
        var warnings = SplitWarnings(stderr).Where(line =>
            line.StartsWith("warning:", StringComparison.OrdinalIgnoreCase)).ToArray();
        return warnings.Length == 0 ? null : string.Join('\n', warnings);
    }

    /// <summary>Identifies a batch diagnostic that can prevent the grammar search from being complete.</summary>
    public static bool IsUnsupportedGrammarWarning(string warning) =>
        warning.Contains("cannot be loaded as an affix rule", StringComparison.OrdinalIgnoreCase);

    /// <summary>The diagnostics among <paramref name="warnings"/> that mean the search may have been incomplete.</summary>
    public static string[] UnsupportedGrammarWarnings(IEnumerable<string> warnings) =>
        warnings.Where(IsUnsupportedGrammarWarning).ToArray();

    /// <summary><see cref="UnsupportedGrammarWarnings"/> of the warnings a batch wrote to standard error.</summary>
    public static string[] UnsupportedGrammarWarningsIn(string standardError) =>
        UnsupportedGrammarWarnings(SplitWarnings(ExtractWarnings(standardError)));

    /// <summary>
    /// The row with <paramref name="warnings"/> added to what was unavailable to it, so that what it did not find is
    /// not read as absent. A word the parser could not segment was never searched and is left as it is.
    /// </summary>
    public static ParseWordEvidence WithUnsupportedGrammar(ParseWordEvidence row, IReadOnlyList<string> warnings) =>
        warnings.Count == 0 || row.InvalidShape ? row : row with { Unavailable = row.Unavailable.Concat(warnings).ToArray() };

    /// <summary>Hashes a file's bytes, independently of parser semantic identities.</summary>
    public static string DigestFile(string path) =>
        "sha256:" + Convert.ToHexStringLower(FileDigestMemo.HashFileBytes(path, FileShare.Read, 128 * 1024, FileOptions.SequentialScan));

    /// <summary>
    /// The identity of a project source: its <c>.fwdata</c> bytes, then each sibling <c>WritingSystemStore/*.ldml</c>
    /// as its name and bytes in ordinal name order. Everything the parser reads from the project is in it, so two
    /// sources that differ in one exemplar character have different identities. A source with no LDML file has the
    /// same identity as <see cref="DigestFile"/> of its <c>.fwdata</c>.
    /// </summary>
    public static string DigestSource(string fwDataPath) => FileDigestMemo.GetOrComputeSourceDigest(fwDataPath, () =>
    {
        var store = Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!, "WritingSystemStore");
        var ldmlFiles = Directory.Exists(store)
            ? Directory.EnumerateFiles(store, "*.ldml", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal).ToArray()
            : [];
        if (ldmlFiles.Length == 0)
            return "sha256:" + Convert.ToHexStringLower(
                FileDigestMemo.HashFileBytes(fwDataPath, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.SequentialScan));
        using var hash = SHA256.Create();
        using (var crypto = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
        {
            using (var fwData = OpenWithoutBlockingWriters(fwDataPath)) fwData.CopyTo(crypto);
            foreach (var file in ldmlFiles)
            {
                var name = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(file));
                using var content = new MemoryStream();
                using (var stream = OpenWithoutBlockingWriters(file)) stream.CopyTo(content);
                var bytes = content.ToArray();
                crypto.Write(BitConverter.GetBytes((long)name.Length));
                crypto.Write(name);
                crypto.Write(BitConverter.GetBytes((long)bytes.Length));
                crypto.Write(bytes);
            }
        }
        return "sha256:" + Convert.ToHexStringLower(hash.Hash!);
    });

    // On Windows any narrower share makes FieldWorks' save of the live project fail while it is being hashed.
    private static FileStream OpenWithoutBlockingWriters(string path) =>
        LinkedFiles.OpenRead(path, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// The digest of each <c>WritingSystemStore/*.ldml</c> by relative name. The <c>.fwdata</c> is left out so a
    /// binding does not hash a large project twice: when <see cref="DigestSource"/> differs and no listed file does,
    /// the <c>.fwdata</c> is the one that changed.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DigestWritingSystemFiles(string fwDataPath)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var store = Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(fwDataPath))!, "WritingSystemStore");
        if (Directory.Exists(store))
            foreach (var file in Directory.EnumerateFiles(store, "*.ldml", SearchOption.TopDirectoryOnly))
                files["WritingSystemStore/" + Path.GetFileName(file)] = DigestFile(file);
        return files;
    }

    /// <summary>Reads the exact parser input rows when their retained bytes still match the invocation.</summary>
    public static IReadOnlyList<string>? ReadVerifiedWords(BatchInvocationEvidence invocation)
    {
        if (string.IsNullOrWhiteSpace(invocation.WordsPath)) return null;
        try
        {
            var snapshot = ReadTextWithDigest(invocation.WordsPath);
            if (snapshot.Sha256 != invocation.WordsSha256) return null;
            using var reader = new StringReader(snapshot.Text);
            var words = new List<string>();
            while (reader.ReadLine() is { } word) words.Add(word);
            return words;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static TextSnapshot ReadTextWithDigest(string path)
    {
        using var stream = new DigestingReadStream(File.OpenRead(path));
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096, leaveOpen: true);
        return new TextSnapshot(reader.ReadToEnd(), stream.Digest);
    }

    internal static bool TextMatchesDigest(string? text, string? digest)
    {
        if (text is null || digest is null || text.StartsWith('\uFEFF')) return false;
        return DigestText(text, includePreamble: false) == digest ||
            DigestText(text, includePreamble: true) == digest;
    }

    internal static string DigestText(string text, bool includePreamble)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (includePreamble) hash.AppendData(Encoding.UTF8.Preamble);
        var encoder = Encoding.UTF8.GetEncoder();
        var bytes = new byte[4096];
        var offset = 0;
        do
        {
            encoder.Convert(text.AsSpan(offset), bytes, flush: true,
                out var charsUsed, out var bytesUsed, out var completed);
            if (bytesUsed > 0) hash.AppendData(bytes.AsSpan(0, bytesUsed));
            offset += charsUsed;
            if (!completed && charsUsed == 0 && bytesUsed == 0)
                throw new InvalidOperationException("UTF-8 encoding made no progress.");
            if (completed) break;
        } while (true);
        return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private sealed class DigestingReadStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public string Digest => "sha256:" + Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            if (read > 0) _hash.AppendData(buffer.AsSpan(offset, read));
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            if (read > 0) _hash.AppendData(buffer[..read]);
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ReadAsyncCore(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        private async ValueTask<int> ReadAsyncCore(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) _hash.AppendData(buffer.Span[..read]);
            return read;
        }
    }
}

/// <summary>
/// The record that some words were measured twice. The first pass stopped them at the per-word time limit; a
/// second invocation of the same parser on the same staged source ran only those words, serially, under
/// <see cref="LimitMs"/>. The retained TSV and morphology files hold the retried rows for those words, and
/// <see cref="FirstPassTsvSha256"/> / <see cref="FirstPassAnalysesSha256"/> keep the first-pass digests.
/// </summary>
/// <remarks>
/// Only primitive members, so two recordings of one invocation still compare equal. A recovered word's row is
/// the same parse the first pass would have produced had it been given more time; a word that stopped again
/// keeps its stopped row, so it still blocks Apply.
/// </remarks>
/// <param name="LimitMs">The longer per-word limit the retry ran under.</param>
/// <param name="Stopped">Words the first pass stopped at the time limit.</param>
/// <param name="Retried">Words actually run again; a record of the former time retry may have left some out. When <see cref="Failure"/> is set, the words the retry was attempted on.</param>
/// <param name="Recovered">Retried words that completed.</param>
/// <param name="StillStopped">Retried words that stopped again.</param>
/// <param name="Words">One tab-separated line per stopped word: index, word, first-pass ms, retry ms or "-", and recovered, still-stopped or not-retried.</param>
public sealed record StoppedWordRetry(
    int LimitMs, int Stopped, int Retried, int Recovered, int StillStopped,
    string RetryInvocationId, string FirstPassTsvSha256, string FirstPassAnalysesSha256,
    string RetryTsvSha256, string RetryAnalysesSha256, string Words)
{
    /// <summary>The name of the retained retry stderr beside the merged TSV.</summary>
    public const string StandardErrorFileName = "retry-stderr.txt";

    public int NotRetried => Stopped - Retried;

    /// <summary>
    /// The parser work limit a Trial's second pass ran the unfinished words under; null for a retry of time-limit stops.
    /// A second pass runs every unfinished word, whether the work limit or the time net stopped it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParserWorkLimit? SecondPassWorkLimit { get; init; }

    /// <summary>How long the second pass took, in seconds; null for a retry of time-limit stops.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SecondPassSeconds { get; init; }

    /// <summary>Why the retry gave nothing, when it was attempted and failed; the stopped rows then stay as the first pass left them.</summary>
    public string? Failure { get; init; }

    /// <summary>The digest of the retained retry stderr at <see cref="StandardErrorFileName"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetryStandardErrorSha256 { get; init; }

    /// <summary>The retained warning lines that apply to the rows supplied by the retry.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GrammarWarnings { get; init; }

    [JsonIgnore]
    public IReadOnlyList<string> GrammarWarningLines => BatchInvocationEvidence.SplitWarnings(GrammarWarnings);

    /// <summary>Names the parser keys a failed retry was attempted on; their rows stayed as the first pass left them.</summary>
    public IEnumerable<string> FailedWords()
    {
        foreach (var line in Words.Split('\n'))
        {
            var fields = line.Split('\t');
            if (fields.Length == 5 && fields[4] == "retry-failed") yield return fields[1];
        }
    }

    /// <summary>Names the exact parser keys whose rows were replaced by the retry.</summary>
    public IEnumerable<string> ReplacedWords()
    {
        foreach (var line in Words.Split('\n'))
        {
            var fields = line.Split('\t');
            if (fields.Length == 5 && fields[4] is "recovered" or "still-stopped")
                yield return fields[1];
        }
    }
}


/// <summary>
/// What a Trial's second pass asked <c>pangloss screen</c> about the words its first pass left unfinished. A sound "no" settles a
/// word as no parse; "yes" and "undecided" never settle one, and a screen that failed settles none (every word is parsed again).
/// </summary>
/// <param name="Words">Unfinished words sent to the screen.</param>
/// <param name="Settled">Words the screen answered "no" (the parser has 0 readings); their rows now read as no parse.</param>
/// <param name="Yes">Words the screen answered "yes"; they are parsed again.</param>
/// <param name="Undecided">Words the screen could not decide (including a "no" that only means the word cannot be segmented); they are parsed again.</param>
/// <param name="Seconds">The time the screen took.</param>
/// <param name="WorkLimit">The second pass's parser work limit, which the words still unfinished are parsed again under.</param>
/// <param name="SettledWords">One tab-separated line per settled word: index and word.</param>
public sealed record SecondPassScreen(int Words, int Settled, int Yes, int Undecided, double Seconds, ParserWorkLimit? WorkLimit,
    string SettledWords)
{
    /// <summary>Why the screen gave no answer (refused, killed, timed out, unreadable); every word was then parsed again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Failure { get; init; }

    /// <summary>Names the indices of the words the screen settled.</summary>
    public IEnumerable<int> SettledIndices()
    {
        foreach (var line in SettledWords.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(line.Split('\t')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index))
                yield return index;
    }

    /// <summary>Names the words the screen settled.</summary>
    public IEnumerable<string> SettledForms() => SettledWords.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split('\t')).Where(fields => fields.Length == 2).Select(fields => fields[1]);
}

/// <summary>Identifies the writing system and casing policy used to expand an Assessment's Selection.</summary>
public sealed record BatchInputProfile(string WritingSystemId, string LdmlDigest, string CasePolicy)
{
    /// <summary>The Assessor expands capitalized inputs using the writing system's whole-word lowercase form.</summary>
    public const string WholeWordLowercase = "fieldworks-whole-word-lowercase-1";
}

/// <summary>Words parsed before this invocation that this list took over.</summary>
/// <param name="SourceTrialJobId">The earlier Trial that parsed some of them; null when all came from the Before side.</param>
/// <param name="Words">How many distinct words were taken.</param>
public sealed record TakenOverParses(
    string? SourceTrialJobId, int Words)
{
    /// <summary>How many of the words the Trial's own Before side parsed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WordsFromBefore { get; init; }

    /// <summary>The work limit of the second pass that settled any of the words; null when none needed one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParserWorkLimit? SecondPassWorkLimit { get; init; }

    /// <summary>That pass's per-word time limit, as <see cref="BatchInvocationEvidence.SecondPassTimeLimitMs"/> says it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SecondPassTimeLimitMs { get; init; }
}
