using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>An index with how it was got, and the digest of the grammar it answers for.</summary>
internal sealed record ParseIndexAt(RealizesParseIndex Index, bool Built, double Seconds, string GrammarDigest)
{
    /// <summary>How many words came from the stored parse (other word lists, this list's cached index, or saved Assessments) instead of being parsed.</summary>
    public int Borrowed { get; init; }

    /// <summary>How many words were hydrated in memory from matching saved Assessment rows (without spans or slots).</summary>
    public int FromAssessment { get; init; }

    /// <summary>How many of <see cref="FromAssessment"/> came from an applied Trial's retained candidate Assessment.</summary>
    public int FromAppliedTrial { get; init; }

    /// <summary>What an answer from this index must say about how the grammar was read, or null.</summary>
    public string? Note { get; init; }
}

/// <summary>Rows already read from the stored indexes of one grammar digest.</summary>
internal sealed record StoredRows(string Digest, IReadOnlyDictionary<string, IndexedWord> Words);

/// <summary>What a caller needs from each word reading.</summary>
internal readonly record struct ReadingRequirements(bool RequiresSpans, bool IncludeTransient = false);

/// <summary>Controls how <see cref="WordReadingStore.Resolve"/> reads, borrows, hydrates, and builds indexes.</summary>
internal sealed record ReadingBuildPolicy(
    string? ProjectPath = null,
    BuildWaiting? Waiting = null,
    IReadOnlyList<string>? Covering = null,
    string? VernacularWritingSystem = null,
    StoredRows? Known = null,
    bool StoredOnly = false,
    bool ForNoParse = false,
    string? Side = null);

/// <summary>In-memory fallback source that supplies missing spanless readings from stored Assessments.</summary>
internal interface IWordReadingSource
{
    string Name { get; }

    bool IsAppliedTrial { get; }

    IReadOnlyDictionary<string, IndexedWord> Read(
        string grammarDigest,
        IReadOnlyList<string> missing,
        IRealizesIndexBuilder builder,
        bool includeTransient,
        HashSet<string> visitedAssessmentIds);
}

/// <summary>
/// Single owner of corpus parse-index caching, coverage verification, span-bearing persistence invariants,
/// in-memory Assessment hydration, lock/build orchestration, and timeout widening/reparse.
/// </summary>
internal static class WordReadingStore
{
    /// <summary>Where the indexes are kept.</summary>
    public static string DefaultRoot => MotifDataPaths.RealizesParseIndexCache;

    /// <summary>The word types as the index keys them: NFD, one per type, in the caller's order, whatever normalization the caller read them in.</summary>
    internal static List<string> Keys(IEnumerable<string> words) =>
        [.. words.Select(WordTypeKey.Of).Distinct(StringComparer.Ordinal)];

    /// <summary>The file name for one grammar digest, parser identity, resolved casing culture and word list, in that order.</summary>
    public static string KeyFor(string grammarDigest, IEnumerable<string> words, string parserIdentity,
        string? vernacularWritingSystem = null) =>
        $"{SharedPrefix(grammarDigest, parserIdentity, vernacularWritingSystem)}{CorpusKey(words, vernacularWritingSystem)}.{RealizesParseIndex.FileTag}.gz";

    // What every index that can lend a row to another has in common.
    private static string SharedPrefix(string grammarDigest, string parserIdentity, string? vernacularWritingSystem) =>
        $"{Bare(grammarDigest)[..16]}-{Bare(parserIdentity)[..16]}-{CultureKey(vernacularWritingSystem)}_";

    private static string CultureKey(string? vernacularWritingSystem) =>
        RealizesParseIndex.ResolveCulture(vernacularWritingSystem).Name is { Length: > 0 } name ? name : "inv";

    private static string CorpusKey(IEnumerable<string> words, string? vernacularWritingSystem = null)
    {
        var culture = RealizesParseIndex.ResolveCulture(vernacularWritingSystem).Name;
        var payload = string.Join("\n", Keys(words).Order(StringComparer.Ordinal));
        if (culture.Length > 0) payload += "\n\0ws=" + culture;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    /// <summary>Reads the project's default vernacular writing system tag from a saved <c>.fwdata</c> file, or null.</summary>
    internal static string? TryReadDefaultVernacular(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
            !path.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            return FwDataIdentityReader.Read(path).WritingSystems
                .FirstOrDefault(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault)?.Id;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The most bytes of indexes kept in one cache folder. An index is 3 to 30 MB compressed; this holds about a dozen of the largest and a few dozen
    /// of the usual size, which covers the live grammar, a Baseline and a few Proposals for a few languages, and stays small enough for a laptop.
    /// </summary>
    internal const long KeepBytes = 384L * 1024 * 1024;

    /// <summary>The most indexes kept in one cache folder, so a run of tiny indexes (tests, small corpora) cannot pile up past the byte cap unseen.</summary>
    internal const int KeepIndexes = 48;

    /// <summary>The folder under the cache root that holds the indexes of twin batches; it counts toward the same cap as the corpus indexes beside it.</summary>
    internal const string TwinsFolder = "twins";

    /// <summary>
    /// Deletes all but the most recently used <paramref name="keep"/> digest entries, and the least recently used indexes until the cache (<paramref name="root"/> and its <see cref="TwinsFolder"/>, together) is within
    /// <see cref="KeepBytes"/> and <see cref="KeepIndexes"/>, never the one just <paramref name="written"/>, and stale temporary, lock and holder files
    /// of <paramref name="root"/>; each delete is its own best effort. Indexes named by an earlier key age out here like any other file.
    /// </summary>
    internal static void Prune(string root, string written, Action<FileInfo>? delete = null, long keepBytes = KeepBytes, int keep = KeepIndexes)
    {
        delete ??= file => file.Delete();
        void Try(FileInfo file)
        {
            try { delete(file); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            var directory = new DirectoryInfo(root);
            var pool = directory.Name == TwinsFolder && directory.Parent is { } parent ? parent : directory;
            var twins = new DirectoryInfo(Path.Combine(pool.FullName, TwinsFolder));
            var all = pool.EnumerateFiles("*.gz").Concat(twins.Exists ? twins.EnumerateFiles("*.gz") : []).ToList();
            var kept = all.Where(file => file.FullName == written).ToList();
            var bytes = kept.Sum(file => file.Length);
            var count = kept.Count;
            foreach (var other in all.Where(file => file.FullName != written).OrderByDescending(file => file.LastWriteTimeUtc))
            {
                if (count < keep && bytes + other.Length <= keepBytes)
                {
                    count++;
                    bytes += other.Length;
                }
                else Try(other);
            }
            foreach (var entry in pool.EnumerateFiles("*" + GrammarDigestMemo.Extension).OrderByDescending(file => file.LastWriteTimeUtc).Skip(keep).ToList()) Try(entry);
            foreach (var marker in directory.EnumerateFiles("*.retried").Concat(directory.EnumerateFiles("*.net")).Where(file => !File.Exists(file.FullName[..^(file.Extension.Length)])).ToList()) Try(marker);
            var stale = DateTime.UtcNow.AddDays(-1);
            foreach (var orphan in directory.EnumerateFiles("*.tmp").Concat(directory.EnumerateFiles("*.lock")).Concat(directory.EnumerateFiles("*.holder")).Concat(directory.EnumerateFiles("*.wait.*")).Where(file => file.LastWriteTimeUtc < stale).ToList())
                // Old is not free: deleting a held lock would let a second build start.
                if (orphan.Extension != ".lock" || BuildLock.IsFree(orphan.FullName)) Try(orphan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The words the machine decided: the batch never answered them (a crash, a lost line), or they timed out, which depends on the load of the
    /// machine that parsed them. The index is kept with them marked by their status. An unanswered word is parsed again once per index
    /// (<paramref name="unanswered"/> is false once it was); a timed-out word is parsed again on every hit, whatever the time net, so a gate never
    /// serves another run's load as fact. A capped word is deterministic under the same grammar and limits and is never parsed again.
    /// <paramref name="timedOut"/> false leaves the timed-out words to the caller that has just parsed them again.
    /// </summary>
    internal static List<string> TransientWords(RealizesParseIndex index, bool timedOut = true, bool unanswered = true) =>
        [.. index.Words.Where(word => (unanswered && word.Value.Status == IndexedStatus.Failed) || (timedOut && word.Value.Status is IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut)).Select(word => word.Key)];

    /// <summary>Beside the index until it is rewritten: its unanswered words were parsed again once.</summary>
    private static string RetriedMarker(string path) => path + ".retried";

    private static bool Retried(string path) => File.Exists(RetriedMarker(path));

    private static void MarkRetried(string path)
    {
        try { File.WriteAllBytes(RetriedMarker(path), []); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static RealizesParseIndex? TryRead(string path, Action<string> notice, bool touch = true, bool deleteCorrupt = true)
    {
        if (!File.Exists(path)) return null;
        string? why = null;
        try
        {
            using var stream = File.OpenRead(path);
            if (RealizesParseIndex.Read(stream) is { } cached)
            {
                if (touch)
                {
                    // A hit counts as a use, so the files kept are the most recently used.
                    try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
                return cached;
            }
            why = "it is not a parse index";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or FormatException or UnauthorizedAccessException)
        {
            why = exception.Message;
        }
        if (!deleteCorrupt) return null;
        notice($"discarding the cached parse index {Path.GetFileName(path)} ({why}); rebuilding it");
        try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// Reads <paramref name="path"/> and verifies it covers every word in <paramref name="expectedWords"/>.
    /// Partial files return null without being deleted.
    /// </summary>
    internal static RealizesParseIndex? TryReadChecked(
        string path,
        IReadOnlyList<string> expectedWords,
        Action<string> notice,
        bool touch = true,
        bool deleteCorrupt = true)
    {
        var cached = TryRead(path, notice, touch, deleteCorrupt);
        return cached is not null && CoversAll(cached, expectedWords) ? cached : null;
    }

    /// <summary>The refusal for an index that is not built where a build is not allowed.</summary>
    internal static SIL.Motif.Contract.Commands.Refusal ColdRefusal(
        string path,
        int? unparsedWords = null,
        int? totalWords = null,
        string? side = null,
        bool forNoParse = false)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["index"] = Path.GetFileName(path),
        };
        if (unparsedWords is { } missing && totalWords is { } total)
        {
            var saved = Math.Max(0, total - missing);
            facts["unparsedWords"] = missing.ToString(CultureInfo.InvariantCulture);
            facts["totalWords"] = total.ToString(CultureInfo.InvariantCulture);
            facts["savedWords"] = saved.ToString(CultureInfo.InvariantCulture);
        }
        if (side is not null) facts["side"] = side;
        if (forNoParse)
            facts["next"] = "rerun without --no-parse, or run `motif assess <fwdata> --words <file> --no-background`";
        var message = forNoParse && unparsedWords is { } unparsed && totalWords is { } totalCount
            ? $"no parse run (--no-parse): {unparsed:N0} of {totalCount:N0} word type(s) have no saved readings on the current grammar, parser build and work limit."
            : "parse index not built: this query reads the parse of the corpus, and a render never builds one.";
        return new(SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexCold,
            SIL.Motif.Contract.Responses.FailureReason.Refused, message, facts);
    }

    /// <summary>The one file, directly under the cache root, that holds the seconds per word type of the last build here.</summary>
    internal const string BuildRateFile = "build-rate";

    /// <summary>A build of fewer word types than this is dominated by start-up and does not set the rate.</summary>
    internal const int MinTypesForRate = 200;

    /// <summary>What the last build here predicts for <paramref name="types"/> word types; no number when no build has been measured.</summary>
    internal static string EstimateText(string rateFile, int types)
    {
        try
        {
            if (File.Exists(rateFile) && double.TryParse(File.ReadAllText(rateFile).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var perType) && double.IsFinite(perType) && perType > 0)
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
            File.WriteAllText(temporary, (seconds / types).ToString("R", CultureInfo.InvariantCulture));
            try { File.Move(temporary, rateFile, true); }
            catch { try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } throw; }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Bare(string digest) => digest[(digest.IndexOf(':') + 1)..];

    /// <summary>The cached index when one exists and covers every word for this grammar, word list and parser build; null otherwise, and nothing is built.</summary>
    public static RealizesParseIndex? TryLoad(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        CancellationToken cancellationToken, string? vernacularWritingSystem = null)
    {
        words = Keys(words);
        vernacularWritingSystem ??= TryReadDefaultVernacular(grammarPath);
        try
        {
            using var grammar = builder.Prepare(grammarPath, root, cancellationToken);
            var path = Path.Combine(root, KeyFor(grammar.Digest, words, builder.Identity, vernacularWritingSystem));
            if (grammar.Note is not null) return null;
            if (!File.Exists(path))
            {
                var lent = Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, words);
                return words.Count > 0 && lent.Count == words.Count ? new RealizesParseIndex(lent) : null;
            }
            return TryReadChecked(path, words, _ => { }, touch: false, deleteCorrupt: false);
        }
        // A grammar that cannot be read or imported has no stored parse; a lookup never fails for it.
        catch (Exception exception) when (exception is IOException or InvalidDataException or RealizesIndexException) { return null; }
    }

    /// <summary>
    /// Reads an already-cached index for <paramref name="words"/> strictly read-only: never acquires a build lock, never spawns PanGloss,
    /// never copies files, and never touches timestamps or deletes corrupt cache entries. Returns null when absent, partial, uncached, or unreadable.
    /// </summary>
    internal static RealizesParseIndex? TryPeek(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, CancellationToken cancellationToken, string? vernacularWritingSystem = null)
    {
        try
        {
            _ = cancellationToken;
            var keyed = Keys(words);
            if (keyed.Count == 0 || !Directory.Exists(root)) return null;
            vernacularWritingSystem ??= TryReadDefaultVernacular(grammarPath);
            var digest = builder.PeekDigest(grammarPath, root);
            if (digest is null) return null;
            var path = Path.Combine(root, KeyFor(digest, keyed, builder.Identity, vernacularWritingSystem));
            if (!File.Exists(path)) return null;
            return TryReadChecked(path, keyed, _ => { }, touch: false, deleteCorrupt: false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or FormatException or UnauthorizedAccessException or RealizesIndexException)
        {
            return null;
        }
    }

    /// <summary>The name a word list's index carries after the grammar, parser and casing it was parsed under.</summary>
    internal static string ListKey(string grammarPath, IReadOnlyList<string> words, string? vernacularWritingSystem, string? project) =>
        CorpusKey(Keys(words), Vernacular(grammarPath, vernacularWritingSystem, project));

    private static string? Vernacular(string grammarPath, string? given, string? project) =>
        given ?? TryReadDefaultVernacular(grammarPath) ?? TryReadDefaultVernacular(project);

    /// <summary>
    /// The rows of <paramref name="words"/> that stored indexes of this grammar, parser and casing already answer for good, whatever list each
    /// was built for. With <paramref name="listKey"/> naming a stored list, every row that list holds instead. Parses nothing; null when none can
    /// be told.
    /// </summary>
    internal static StoredRows? StoredWords(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        CancellationToken cancellationToken, string? vernacularWritingSystem = null, string? project = null, string? listKey = null)
    {
        vernacularWritingSystem = Vernacular(grammarPath, vernacularWritingSystem, project);
        try
        {
            if (!Directory.Exists(root) || !Directory.EnumerateFiles(root, $"*-{CultureKey(vernacularWritingSystem)}_*.{RealizesParseIndex.FileTag}.gz").Any())
                return null;
            using var grammar = builder.Prepare(grammarPath, root, cancellationToken);
            if (grammar.Note is not null) return null;
            var keyed = Keys(words);
            // The key comes from a cursor, so only the shape this cache writes reaches a file name.
            if (listKey is { Length: 16 } && listKey.All(char.IsAsciiHexDigitLower))
            {
                var named = Path.Combine(root, $"{SharedPrefix(grammar.Digest, builder.Identity, vernacularWritingSystem)}{listKey}.{RealizesParseIndex.FileTag}.gz");
                if (File.Exists(named))
                {
                    using var stream = File.OpenRead(named);
                    var wanted = keyed.ToHashSet(StringComparer.Ordinal);
                    if (RealizesParseIndex.Read(stream, (word, _) => wanted.Contains(word)) is { } list) return new StoredRows(grammar.Digest, list.Words);
                }
            }
            return new StoredRows(grammar.Digest, Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, keyed));
        }
        // A lookup never fails a query: what it cannot tell is parsed, and the parse reports what is wrong.
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or RealizesIndexException) { return null; }
    }

    // The work cap is part of the name, so a capped word would stop there again; time and memory depend on the run.
    private static bool IsSettled(IndexedStatus status) => status is IndexedStatus.Ok or IndexedStatus.Capped or IndexedStatus.Unsegmentable;

    // Settled rows of the wanted words, newest file first until none is missing; a damaged file lends nothing.
    private static Dictionary<string, IndexedWord> Settled(string root, string grammarDigest, string parserIdentity, string? vernacularWritingSystem,
        IReadOnlyList<string> wanted)
    {
        var found = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        var missing = wanted.ToHashSet(StringComparer.Ordinal);
        var pool = new IndexPool();
        List<FileInfo> files;
        try
        {
            files = [.. new DirectoryInfo(root).EnumerateFiles($"{SharedPrefix(grammarDigest, parserIdentity, vernacularWritingSystem)}*.{RealizesParseIndex.FileTag}.gz")
                .OrderByDescending(file => file.LastWriteTimeUtc)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return found; }
        foreach (var file in files)
        {
            if (missing.Count == 0) break;
            try
            {
                using var stream = file.OpenRead();
                var held = RealizesParseIndex.Read(stream, (word, status) => IsSettled(status) && missing.Contains(word), pool);
                if (held is null || held.Words.Count == 0) continue;
                foreach (var (word, answer) in held.Words)
                    if (missing.Remove(word)) found[word] = answer;
                // A file that lends is in use, so it is kept.
                file.LastWriteTimeUtc = DateTime.UtcNow;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>
    /// Resolves readings for <paramref name="words"/> under <paramref name="requirements"/> and <paramref name="policy"/>,
    /// consulting cached span-bearing indexes first, then ordered <paramref name="sources"/> (only when <see cref="ReadingRequirements.RequiresSpans"/> is false),
    /// and finally building missing words when allowed.
    /// </summary>
    internal static ParseIndexAt Resolve(
        string root,
        string grammarPath,
        IReadOnlyList<string> words,
        IRealizesIndexBuilder builder,
        ReadingRequirements requirements,
        ReadingBuildPolicy policy,
        Action<string> notice,
        CancellationToken cancellationToken,
        IReadOnlyList<IWordReadingSource>? sources = null)
    {
        var activeSources = requirements.RequiresSpans
            ? null
            : sources ?? DefaultAssessmentSources(policy.ProjectPath, grammarPath);
        return GetOrBuildInternal(
            root, grammarPath, words, builder, notice, cancellationToken,
            policy.ProjectPath, policy.Waiting, policy.Covering, policy.VernacularWritingSystem,
            policy.Known, policy.StoredOnly, activeSources, requirements.IncludeTransient,
            policy.Side, policy.ForNoParse);
    }

    /// <summary>
    /// The default ordered fallback sources for spanless readings: applied Trial candidate Assessments first,
    /// then all matching saved Assessments on the same grammar, parser key, and work limits.
    /// </summary>
    internal static IReadOnlyList<IWordReadingSource>? DefaultAssessmentSources(string? projectPath, string grammarPath) =>
        string.IsNullOrWhiteSpace(projectPath)
            ? null
            :
            [
                new AppliedTrialAssessmentSource(projectPath, grammarPath),
                new SavedAssessmentSource(projectPath, grammarPath),
            ];

    /// <summary>
    /// Reuses readings from promoted or bound applied Trial candidate Assessments (<c>CurrentAssessmentId</c> and
    /// <c>BeforeAssessmentBinding</c> rows with <c>ProposalId IS NOT NULL</c>) before standalone runs.
    /// </summary>
    internal sealed class AppliedTrialAssessmentSource(string projectPath, string grammarPath) : IWordReadingSource
    {
        public string Name => "applied-trial";
        public bool IsAppliedTrial => true;

        public IReadOnlyDictionary<string, IndexedWord> Read(
            string grammarDigest, IReadOnlyList<string> missing, IRealizesIndexBuilder builder,
            bool includeTransient, HashSet<string> visitedAssessmentIds)
        {
            var found = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
            if (missing.Count == 0 || string.IsNullOrWhiteSpace(projectPath)) return found;
            if (PanGlossIndexBuilder.HasParseSettingEnvironment()) return found;
            var parserKey = builder.ParserKeyFor(grammarPath);
            var limits = builder.Limits;
            if (string.IsNullOrWhiteSpace(parserKey) || limits is null) return found;

            var absent = CommandOutcome<Dictionary<string, IndexedWord>>.Success(found);
            ProjectStoreCommand.ReadExisting(projectPath, absent, (database, _) =>
            {
                var repository = new AssessmentRepository(database);
                var candidates = new List<string>();
                if (repository.GetCurrentHeader() is { ProposalId: not null } current)
                    candidates.Add(current.AssessmentId);

                using (var connection = database.OpenConnection())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT a.AssessmentId
                        FROM BeforeAssessmentBinding b
                        JOIN Assessments a ON a.AssessmentId = b.AssessmentId
                        WHERE a.ProposalId IS NOT NULL
                        GROUP BY a.AssessmentId
                        ORDER BY MAX(b.Id) DESC;
                        """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetString(0);
                        if (!candidates.Contains(id, StringComparer.Ordinal))
                            candidates.Add(id);
                    }
                }

                if (candidates.Count > 0)
                {
                    foreach (var (word, answer) in SavedAssessmentReadings.ReadFromAssessments(
                        repository, candidates, grammarDigest, parserKey, limits, missing, includeTransient, visitedAssessmentIds))
                        found[word] = answer;
                }
                return CommandOutcome<Dictionary<string, IndexedWord>>.Success(found);
            });
            return found;
        }
    }

    /// <summary>Reuses readings from matching saved Assessment rows ordered newest first.</summary>
    internal sealed class SavedAssessmentSource(string projectPath, string grammarPath) : IWordReadingSource
    {
        public string Name => "saved-assessment";
        public bool IsAppliedTrial => false;

        public IReadOnlyDictionary<string, IndexedWord> Read(
            string grammarDigest, IReadOnlyList<string> missing, IRealizesIndexBuilder builder,
            bool includeTransient, HashSet<string> visitedAssessmentIds)
        {
            var found = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
            if (missing.Count == 0 || string.IsNullOrWhiteSpace(projectPath)) return found;
            if (PanGlossIndexBuilder.HasParseSettingEnvironment()) return found;
            var parserKey = builder.ParserKeyFor(grammarPath);
            var limits = builder.Limits;
            if (string.IsNullOrWhiteSpace(parserKey) || limits is null) return found;

            var absent = CommandOutcome<Dictionary<string, IndexedWord>>.Success(found);
            ProjectStoreCommand.ReadExisting(projectPath, absent, (database, _) =>
            {
                var repository = new AssessmentRepository(database);
                var runs = repository.ListByGrammar(grammarDigest, parserKey, PanGlossInterfaceVersions.GrammarDigestSemantics);
                foreach (var (word, answer) in SavedAssessmentReadings.ReadFromAssessments(
                    repository, runs, grammarDigest, parserKey, limits, missing, includeTransient, visitedAssessmentIds))
                    found[word] = answer;
                return CommandOutcome<Dictionary<string, IndexedWord>>.Success(found);
            });
            return found;
        }
    }

    /// <summary>Formats the human-readable note when Assessment readings were hydrated in memory.</summary>
    internal static string? AssessmentReuseNote(ParseIndexAt index, string? prefix = null)
    {
        if (index.FromAssessment <= 0) return null;
        var appliedSuffix = index.FromAppliedTrial > 0
            ? $" ({index.FromAppliedTrial:N0} from an applied Trial's retained Assessment)"
            : "";
        return $"{prefix}{index.FromAssessment:N0} word type(s) were read from saved Assessment readings without morph spans or template slots{appliedSuffix}.";
    }

    /// <summary>
    /// The cached index, or one built now, with the digest of the grammar it answers for (the revision a caller measured at).
    /// </summary>
    public static ParseIndexAt GetOrBuild(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, Action<string> notice, CancellationToken cancellationToken, string? project = null, BuildWaiting? waiting = null,
        IReadOnlyList<string>? covering = null, string? vernacularWritingSystem = null, StoredRows? known = null, bool storedOnly = false,
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, IndexedWord>>? assessmentFallback = null,
        string? side = null, bool forNoParse = false)
    {
        IReadOnlyList<IWordReadingSource>? sources = assessmentFallback is null
            ? null
            : [new DelegateReadingSource(assessmentFallback)];
        return GetOrBuildInternal(root, grammarPath, words, builder, notice, cancellationToken, project, waiting, covering,
            vernacularWritingSystem, known, storedOnly, sources, includeTransient: forNoParse, side, forNoParse);
    }

    private sealed class DelegateReadingSource(
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, IndexedWord>> callback) : IWordReadingSource
    {
        public string Name => "assessment";
        public bool IsAppliedTrial => false;
        public IReadOnlyDictionary<string, IndexedWord> Read(
            string grammarDigest, IReadOnlyList<string> missing, IRealizesIndexBuilder builder,
            bool includeTransient, HashSet<string> visitedAssessmentIds) =>
            callback(grammarDigest, missing);
    }

    private static ParseIndexAt GetOrBuildInternal(
        string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, Action<string> notice, CancellationToken cancellationToken,
        string? project, BuildWaiting? waiting, IReadOnlyList<string>? covering, string? vernacularWritingSystem,
        StoredRows? known, bool storedOnly, IReadOnlyList<IWordReadingSource>? sources, bool includeTransient,
        string? side, bool forNoParse)
    {
        ParseIndexAt Once() => GetOrBuildOnce(
            root, grammarPath, words, builder, notice, cancellationToken, project, waiting, covering,
            vernacularWritingSystem, known, storedOnly, sources, includeTransient, side, forNoParse);
        try { return Once(); }
        catch (GrammarChangedException changed)
        {
            notice(changed.Message + " Its answers are discarded and it is parsed again.");
            return Once();
        }
    }

    private static (Dictionary<string, IndexedWord> Rows, int FromAppliedTrial) HydrateFromSources(
        IReadOnlyList<IWordReadingSource>? sources,
        string grammarDigest,
        IReadOnlyList<string> missing,
        IRealizesIndexBuilder builder,
        bool includeTransient,
        IReadOnlyDictionary<string, IndexedWord>? alreadyHave)
    {
        var hydrated = new Dictionary<string, IndexedWord>(StringComparer.Ordinal);
        var fromApplied = new HashSet<string>(StringComparer.Ordinal);
        if (sources is null || sources.Count == 0 || missing.Count == 0)
            return (hydrated, 0);

        var remaining = missing;
        var visitedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (remaining.Count == 0) break;
            var batch = source.Read(grammarDigest, remaining, builder, includeTransient, visitedIds);
            var changed = false;
            foreach (var (word, answer) in batch)
            {
                if (alreadyHave?.ContainsKey(word) == true) continue;
                if (hydrated.TryGetValue(word, out var existing))
                {
                    if (!existing.IsTransient || answer.IsTransient) continue;
                    hydrated[word] = answer;
                    if (source.IsAppliedTrial) fromApplied.Add(word);
                    else fromApplied.Remove(word);
                    changed = true;
                    continue;
                }
                hydrated[word] = answer;
                if (source.IsAppliedTrial) fromApplied.Add(word);
                changed = true;
            }
            if (changed)
                remaining = [.. remaining.Where(word => !hydrated.TryGetValue(word, out var held) || held.IsTransient)];
        }
        return (hydrated, fromApplied.Count);
    }

    private static ParseIndexAt GetOrBuildOnce(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        Action<string> notice, CancellationToken cancellationToken, string? project, BuildWaiting? waiting, IReadOnlyList<string>? covering,
        string? vernacularWritingSystem, StoredRows? known, bool storedOnly,
        IReadOnlyList<IWordReadingSource>? sources, bool includeTransient,
        string? side, bool forNoParse)
    {
        words = Keys(words);
        vernacularWritingSystem = Vernacular(grammarPath, vernacularWritingSystem, project);
        var clock = Stopwatch.StartNew();
        var rateFile = Path.Combine(root, BuildRateFile);
        using var grammar = builder.Prepare(grammarPath, root, cancellationToken);
        string PathNow() => Path.Combine(root, KeyFor(grammar.Digest, words, builder.Identity, vernacularWritingSystem));
        var path = PathNow();
        ParseIndexAt At(RealizesParseIndex index, bool built) => new(index, built, Math.Round(clock.Elapsed.TotalSeconds, 1), grammar.Digest);
        // A grammar read only in part answers this query and no other: nothing is read from the cache or written to it.
        ParseIndexAt Unkept()
        {
            notice(grammar.Note!);
            if (words.Count == 0) return At(new RealizesParseIndex(new Dictionary<string, IndexedWord>()), false) with { Note = grammar.Note };
            if (!builder.CanBuild) throw new SIL.Motif.Contract.Query.QueryRefusalException(ColdRefusal(path, words.Count, words.Count, side, forNoParse));
            var parsed = builder.Build(grammar.Path, words, null, notice, cancellationToken);
            try
            {
                using var memoryScope = MemoryBudget.Doing($"reading the parse of {words.Count} word types");
                return At(RealizesParseIndex.FromBatch(parsed, words, vernacularWritingSystem: vernacularWritingSystem), true) with { Note = grammar.Note };
            }
            finally { PanGlossIndexBuilder.DiscardBatch(parsed); }
        }
        if (grammar.Note is not null)
            return storedOnly ? At(new RealizesParseIndex(new Dictionary<string, IndexedWord>()), false) with { Note = grammar.Note } : Unkept();
        if (covering is not null && TryReadChecked(Path.Combine(root, KeyFor(grammar.Digest, covering, builder.Identity, vernacularWritingSystem)), covering, notice) is { } whole
            && words.All(word => whole.Get(word) is { Status: not (IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut or IndexedStatus.Failed) }))
            return At(whole, false) with { Borrowed = words.Count };
        if (words.Count == 0) return At(new RealizesParseIndex(new Dictionary<string, IndexedWord>()), false);
        var stored = TryReadChecked(path, words, notice);
        if (storedOnly)
        {
            var held = stored ?? new RealizesParseIndex(Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, words));
            var missingStored = words.Where(word => held.Get(word) is null).ToList();
            var (hydrated, fromAppliedTrial) = HydrateFromSources(sources, grammar.Digest, missingStored, builder, includeTransient, held.Words);
            if (hydrated.Count > 0)
                held = new RealizesParseIndex(MergeRows(held.Words, hydrated));
            return At(held, false) with
            {
                Borrowed = words.Count(word => held.Get(word) is not null),
                FromAssessment = hydrated.Count,
                FromAppliedTrial = fromAppliedTrial,
            };
        }
        // A parse is due, so take the input now and key on what it really holds.
        var due = builder.CanBuild && (stored is null || HasWordsToParse(path, stored, builder));
        // With nothing stored the input is taken only after the wait, so a query that waits holds no copy.
        if (due && stored is not null)
        {
            var keyed = grammar.Digest;
            grammar.Take();
            if (grammar.Note is not null) return Unkept();
            if (grammar.Digest != keyed)
            {
                path = PathNow();
                stored = TryReadChecked(path, words, notice);
            }
        }
        if (stored is { } hit0)
        {
            // Only a grammar already taken is parsed again, so nothing is stored under a key it was not read for.
            var (hit, widened) = due ? WidenTimeouts(root, path, hit0, grammar, grammarPath, project, builder, notice, waiting, cancellationToken, vernacularWritingSystem) : (hit0, 0);
            // Widening has just parsed the timed-out words again; this load does not parse them twice.
            var timedOut = widened == 0;
            var (final, reparsed) = due && TransientWords(hit, timedOut, !Retried(path)).Count > 0
                ? Reparse(root, path, hit, grammar, grammarPath, project, builder, notice, waiting, cancellationToken, timedOut, vernacularWritingSystem)
                : (hit, 0);
            var present = words.Count(word => final.Get(word) is not null);
            var reused = Math.Max(0, present - widened - reparsed);
            return At(final, false) with { Borrowed = reused };
        }
        while (true)
        {
            var lent = known?.Digest == grammar.Digest
                ? words.Where(known.Words.ContainsKey).ToDictionary(word => word, word => known.Words[word], StringComparer.Ordinal)
                : Settled(root, grammar.Digest, builder.Identity, vernacularWritingSystem, words);
            IReadOnlyList<string> missing = lent.Count == 0 ? words : [.. words.Where(word => !lent.ContainsKey(word))];
            // Hydrate missing words in memory from matching saved Assessments (never written into *.v11.gz).
            var (fromAssessment, fromAppliedTrial) = HydrateFromSources(sources, grammar.Digest, missing, builder, includeTransient, lent);
            if (fromAssessment.Count > 0)
                missing = [.. missing.Where(word => !fromAssessment.ContainsKey(word))];
            if (missing.Count == 0)
            {
                var combined = fromAssessment.Count == 0 ? lent : MergeRows(lent, fromAssessment);
                return At(new RealizesParseIndex(combined), false) with
                {
                    Borrowed = combined.Count,
                    FromAssessment = fromAssessment.Count,
                    FromAppliedTrial = fromAppliedTrial,
                };
            }
            if (!builder.CanBuild) throw new SIL.Motif.Contract.Query.QueryRefusalException(ColdRefusal(path, missing.Count, words.Count, side, forNoParse));
            Directory.CreateDirectory(root);
            using var buildLock = BuildLock.Acquire(path, grammarPath, project, missing.Count, notice, waiting ?? BuildWaiting.Default, cancellationToken);
            // The process that held the lock may have written the index while this one waited.
            if (buildLock is not null && TryReadChecked(path, words, notice) is { } built)
                return At(built, false) with { Borrowed = words.Count(word => built.Get(word) is not null) };
            var keyed = grammar.Digest;
            grammar.Take();
            if (grammar.Note is not null) return Unkept();
            if (grammar.Digest != keyed)
            {
                path = PathNow();
                continue;
            }
            notice($"building parse index for {missing.Count} word types (one-off per grammar content, word and PanGloss build); {EstimateText(rateFile, missing.Count)}");
            var buildClock = Stopwatch.StartNew();
            // Only the holder has a PanGloss child, bound to the holder's process; a waiter has none and kills nothing.
            var analyses = builder.Build(grammar.Path, missing, buildLock is null ? null : buildLock.Progress, notice, cancellationToken);
            RecordRate(rateFile, buildClock.Elapsed.TotalSeconds, missing.Count);
            try
            {
                grammar.RequireUnchanged();
                using var memoryScope = MemoryBudget.Doing($"reading the parse of {missing.Count} word types");
                var index = RealizesParseIndex.FromBatch(analyses, missing, vernacularWritingSystem: vernacularWritingSystem);
                // Keep only span-bearing rows in *.v11.gz; never persist Assessment rows.
                var toStore = new Dictionary<string, IndexedWord>(index.Words, StringComparer.Ordinal);
                foreach (var (word, answer) in lent) toStore[word] = answer;
                var (storedOk, storePath) = StoreSpanBearing(root, grammar.Digest, builder.Identity, vernacularWritingSystem, toStore, notice);
                if (storedOk) WriteNet(storePath, builder);
                var returned = fromAssessment.Count == 0 ? toStore : MergeRows(toStore, fromAssessment);
                return At(new RealizesParseIndex(returned), true) with
                {
                    Borrowed = lent.Count + fromAssessment.Count,
                    FromAssessment = fromAssessment.Count,
                    FromAppliedTrial = fromAppliedTrial,
                };
            }
            finally
            {
                PanGlossIndexBuilder.DiscardBatch(analyses);
            }
        }
    }

    private static bool CoversAll(RealizesParseIndex index, IReadOnlyList<string> words) =>
        words.All(word => index.Get(word) is not null);

    private static Dictionary<string, IndexedWord> MergeRows(
        IReadOnlyDictionary<string, IndexedWord> primary,
        IReadOnlyDictionary<string, IndexedWord> fallback)
    {
        var merged = new Dictionary<string, IndexedWord>(primary.Count + fallback.Count, StringComparer.Ordinal);
        foreach (var (word, answer) in primary) merged[word] = answer;
        foreach (var (word, answer) in fallback) merged.TryAdd(word, answer);
        return merged;
    }

    // Whether serving this stored index would run the parser over some of its words first.
    private static bool HasWordsToParse(string path, RealizesParseIndex index, IRealizesIndexBuilder builder) =>
        TimedOutUnderShorterNet(path, index, builder).Count > 0 || TransientWords(index, unanswered: !Retried(path)).Count > 0;

    /// <summary>
    /// Persists span-bearing rows keyed strictly to <paramref name="rows"/>' own word set.
    /// Throws <see cref="InvalidOperationException"/> if any row carries <see cref="IndexedWord.FromAssessment"/>.
    /// </summary>
    internal static (bool Stored, string Path) StoreSpanBearing(
        string root,
        string grammarDigest,
        string parserIdentity,
        string? vernacularWritingSystem,
        IReadOnlyDictionary<string, IndexedWord> rows,
        Action<string> notice)
    {
        if (rows.Count == 0) return (false, "");
        foreach (var (word, answer) in rows)
            if (answer.FromAssessment)
                throw new InvalidOperationException($"Refusing to persist Assessment-hydrated reading for '{word}' into the parse index cache.");

        var storePath = Path.Combine(root, KeyFor(grammarDigest, rows.Keys, parserIdentity, vernacularWritingSystem));
        var index = new RealizesParseIndex(rows);
        var temporary = storePath + "." + Environment.ProcessId + ".tmp";
        try
        {
            Directory.CreateDirectory(root);
            using (var stream = File.Create(temporary)) index.Write(stream);
            File.Move(temporary, storePath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (Exception left) when (left is IOException or UnauthorizedAccessException) { }
            notice($"the parse was not stored, so a later query parses these words again; this answer stands ({exception.Message})");
            return (false, storePath);
        }
        try { File.Delete(RetriedMarker(storePath)); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        Prune(root, storePath);
        return (true, storePath);
    }

    /// <summary>Beside the index: the time net, in milliseconds, its last parse ran under.</summary>
    private static string NetFile(string path) => path + ".net";

    // Sets the net record; shorterOnly keeps the shorter of it and this builder's.
    private static void WriteNet(string path, IRealizesIndexBuilder builder, bool shorterOnly = false)
    {
        try
        {
            if (builder.TimeNetMs is not { } net)
            {
                if (!shorterOnly) File.Delete(NetFile(path));
                return;
            }
            if (shorterOnly) net = Math.Min(net, StoredNet(path));
            var temp = NetFile(path) + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, net.ToString(CultureInfo.InvariantCulture));
            File.Move(temp, NetFile(path), true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static long StoredNet(string path) =>
        File.Exists(NetFile(path)) && long.TryParse(File.ReadAllText(NetFile(path)).Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var net) ? net : 0;

    /// <summary>The words that timed out, when the net this builder runs under is longer than the one the index was parsed under (none when it is not).</summary>
    internal static List<string> TimedOutUnderShorterNet(string path, RealizesParseIndex index, IRealizesIndexBuilder builder)
    {
        if (builder.TimeNetMs is not { } now) return [];
        var timedOut = index.Words.Where(word => word.Value.Status is IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut).Select(word => word.Key).ToList();
        return timedOut.Count > 0 && StoredNet(path) < now ? timedOut : [];
    }

    // A word that timed out under a shorter net than this query's is parsed again.
    private static (RealizesParseIndex Index, int Reparsed) WidenTimeouts(string root, string path, RealizesParseIndex hit, PreparedGrammar grammar, string grammarPath,
        string? project, IRealizesIndexBuilder builder, Action<string> notice, BuildWaiting? waiting, CancellationToken cancellationToken,
        string? vernacularWritingSystem)
    {
        if (TimedOutUnderShorterNet(path, hit, builder).Count == 0) return (hit, 0);
        try
        {
            using var buildLock = BuildLock.Acquire(path, grammarPath, project, 0, notice, waiting ?? BuildWaiting.Default, cancellationToken);
            var current = buildLock is not null && TryReadChecked(path, [.. hit.Words.Keys], notice) is { } fresh ? fresh : hit;
            var again = TimedOutUnderShorterNet(path, current, builder);
            if (again.Count == 0) return (current, 0);
            notice($"parsing again the {again.Count} word types that timed out under a shorter time limit");
            var analyses = builder.Build(grammar.Path, again, buildLock is null ? null : buildLock.Progress, notice, cancellationToken);
            try
            {
                grammar.RequireUnchanged();
                var merged = new Dictionary<string, IndexedWord>(current.Words, StringComparer.Ordinal);
                foreach (var (word, answer) in RealizesParseIndex.FromBatch(analyses, again, vernacularWritingSystem: vernacularWritingSystem).Words.Where(answer => answer.Value.Status != IndexedStatus.Failed))
                    merged[word] = answer;
                current = new RealizesParseIndex(merged);
                var (storedOk, storePath) = StoreSpanBearing(root, grammar.Digest, builder.Identity, vernacularWritingSystem, merged, notice);
                if (storedOk) WriteNet(storePath, builder);
                return (current, again.Count);
            }
            finally { PanGlossIndexBuilder.DiscardBatch(analyses); }
        }
        catch (Exception exception) when (exception is RealizesIndexException
            || exception is SIL.Motif.Contract.Query.QueryRefusalException { Refusal.Code: SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy })
        {
            notice("the parse index kept its timed-out words: " + exception.Message);
            return (hit, 0);
        }
    }

    // Parses the unanswered words once per index; a busy lock or failed parse serves the hit as it is.
    private static (RealizesParseIndex Index, int Reparsed) Reparse(string root, string path, RealizesParseIndex hit, PreparedGrammar grammar, string grammarPath,
        string? project, IRealizesIndexBuilder builder, Action<string> notice, BuildWaiting? waiting, CancellationToken cancellationToken, bool timedOut = true,
        string? vernacularWritingSystem = null)
    {
        try
        {
            using var buildLock = BuildLock.Acquire(path, grammarPath, project, TransientWords(hit, timedOut, !Retried(path)).Count, notice, waiting ?? BuildWaiting.Default, cancellationToken);
            // Another process may have parsed them again while this one waited.
            var current = buildLock is not null && TryReadChecked(path, [.. hit.Words.Keys], notice) is { } fresh ? fresh : hit;
            var again = TransientWords(current, timedOut, !Retried(path));
            if (again.Count == 0) return (current, 0);
            notice($"parsing again the {again.Count} word types of the parse index that got no answer or timed out");
            var analyses = builder.Build(grammar.Path, again, buildLock is null ? null : buildLock.Progress, notice, cancellationToken);
            try
            {
                grammar.RequireUnchanged();
                var changed = RealizesParseIndex.FromBatch(analyses, again, vernacularWritingSystem: vernacularWritingSystem).Words.Where(answer => answer.Value.Status != IndexedStatus.Failed).ToList();
                // Words that timed out again with the same status are parsed next load anyway, so skip rewriting.
                if (changed.Any(answer => answer.Value.Status != current.Words[answer.Key].Status ||
                    answer.Value.Status is not (IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut)))
                {
                    var merged = new Dictionary<string, IndexedWord>(current.Words, StringComparer.Ordinal);
                    foreach (var (word, answer) in changed) merged[word] = answer;
                    current = new RealizesParseIndex(merged);
                    var (storedOk, storePath) = StoreSpanBearing(root, grammar.Digest, builder.Identity, vernacularWritingSystem, merged, notice);
                    if (storedOk) WriteNet(storePath, builder, shorterOnly: true);
                }
                MarkRetried(path);
                return (current, again.Count);
            }
            finally { PanGlossIndexBuilder.DiscardBatch(analyses); }
        }
        catch (Exception exception) when (exception is RealizesIndexException
            || exception is SIL.Motif.Contract.Query.QueryRefusalException { Refusal.Code: SIL.Motif.Contract.Commands.RefusalCodes.QueryParseIndexBusy })
        {
            notice("the parse index kept its unanswered words: " + exception.Message);
            return (hit, 0);
        }
    }
}

/// <summary>
/// Thin forwarding facade over <see cref="WordReadingStore"/> kept for existing call sites and tests.
/// </summary>
internal static class RealizesParseIndexCache
{
    public static string DefaultRoot => WordReadingStore.DefaultRoot;

    internal static List<string> Keys(IEnumerable<string> words) => WordReadingStore.Keys(words);

    public static string KeyFor(string grammarDigest, IEnumerable<string> words, string parserIdentity,
        string? vernacularWritingSystem = null) =>
        WordReadingStore.KeyFor(grammarDigest, words, parserIdentity, vernacularWritingSystem);

    internal static string? TryReadDefaultVernacular(string? path) => WordReadingStore.TryReadDefaultVernacular(path);

    internal const long KeepBytes = WordReadingStore.KeepBytes;
    internal const int KeepIndexes = WordReadingStore.KeepIndexes;
    internal const string TwinsFolder = WordReadingStore.TwinsFolder;
    internal const string BuildRateFile = WordReadingStore.BuildRateFile;
    internal const int MinTypesForRate = WordReadingStore.MinTypesForRate;

    internal static void Prune(string root, string written, Action<FileInfo>? delete = null, long keepBytes = KeepBytes, int keep = KeepIndexes) =>
        WordReadingStore.Prune(root, written, delete, keepBytes, keep);

    internal static List<string> TransientWords(RealizesParseIndex index, bool timedOut = true, bool unanswered = true) =>
        WordReadingStore.TransientWords(index, timedOut, unanswered);

    internal static SIL.Motif.Contract.Commands.Refusal ColdRefusal(
        string path, int? unparsedWords = null, int? totalWords = null, string? side = null, bool forNoParse = false) =>
        WordReadingStore.ColdRefusal(path, unparsedWords, totalWords, side, forNoParse);

    internal static string EstimateText(string rateFile, int types) => WordReadingStore.EstimateText(rateFile, types);

    public static RealizesParseIndex? TryLoad(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        CancellationToken cancellationToken, string? vernacularWritingSystem = null) =>
        WordReadingStore.TryLoad(root, grammarPath, words, builder, cancellationToken, vernacularWritingSystem);

    public static ParseIndexAt GetOrBuild(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, Action<string> notice, CancellationToken cancellationToken, string? project = null, BuildWaiting? waiting = null,
        IReadOnlyList<string>? covering = null, string? vernacularWritingSystem = null, StoredRows? known = null, bool storedOnly = false,
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, IndexedWord>>? assessmentFallback = null,
        string? side = null, bool forNoParse = false) =>
        WordReadingStore.GetOrBuild(root, grammarPath, words, builder, notice, cancellationToken, project, waiting,
            covering, vernacularWritingSystem, known, storedOnly, assessmentFallback, side, forNoParse);

    internal static RealizesParseIndex? TryPeek(string root, string grammarPath, IReadOnlyList<string> words,
        IRealizesIndexBuilder builder, CancellationToken cancellationToken, string? vernacularWritingSystem = null) =>
        WordReadingStore.TryPeek(root, grammarPath, words, builder, cancellationToken, vernacularWritingSystem);

    internal static string ListKey(string grammarPath, IReadOnlyList<string> words, string? vernacularWritingSystem, string? project) =>
        WordReadingStore.ListKey(grammarPath, words, vernacularWritingSystem, project);

    internal static StoredRows? StoredWords(string root, string grammarPath, IReadOnlyList<string> words, IRealizesIndexBuilder builder,
        CancellationToken cancellationToken, string? vernacularWritingSystem = null, string? project = null, string? listKey = null) =>
        WordReadingStore.StoredWords(root, grammarPath, words, builder, cancellationToken, vernacularWritingSystem, project, listKey);

    internal static List<string> TimedOutUnderShorterNet(string path, RealizesParseIndex index, IRealizesIndexBuilder builder) =>
        WordReadingStore.TimedOutUnderShorterNet(path, index, builder);
}
