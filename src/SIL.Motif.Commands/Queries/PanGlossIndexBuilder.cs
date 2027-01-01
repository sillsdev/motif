using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Projects;
using SIL.Motif.Host.Timing;
using SIL.Motif.Worker;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The grammar one query parses: what the parser reads of it as a digest, and the input that was digested, which a remembered digest takes only
/// when a parse needs it; disposing releases what holds that input.
/// </summary>
internal sealed class PreparedGrammar : IDisposable
{
    private Func<PreparedGrammar>? _take;
    private string? _path;
    private IDisposable? _held;

    /// <summary>
    /// A grammar whose input is already at <paramref name="path"/>; <paramref name="held"/> is what keeps it there unchanged, a private folder
    /// or a lease.
    /// </summary>
    public PreparedGrammar(string digest, string path, IDisposable? held) => (Digest, _path, _held) = (digest, path, held);

    /// <summary>A grammar known by its <paramref name="remembered"/> digest, whose input <paramref name="take"/> makes on demand.</summary>
    public PreparedGrammar(string remembered, Func<PreparedGrammar> take) => (Digest, _take) = (remembered, take);

    /// <summary>What the parser reads, as <c>sha256:</c> and hex; <see cref="Take"/> replaces a remembered one that the input does not hold.</summary>
    public string Digest { get; private set; }

    /// <summary>Asks, after a parse, whether an input read in place still holds what <see cref="Digest"/> stands for; null for a private one.</summary>
    public Func<bool>? Changed { get; private set; }

    /// <summary>Why the input is not the whole grammar, or null. Answers from such an input carry this and are not stored.</summary>
    public string? Note { get; set; }

    /// <summary>A grammar read where it is, at <paramref name="path"/>.</summary>
    public PreparedGrammar(string digest, string path, IDisposable held, Func<bool> changed) : this(digest, path, held) => Changed = changed;

    /// <summary>Throws when the parse just run may have read something else than <see cref="Digest"/>; its answers are then discarded.</summary>
    public void RequireUnchanged()
    {
        if (Changed?.Invoke() == true) throw new GrammarChangedException();
    }

    /// <summary>The file the parser is run on.</summary>
    public string Path
    {
        get
        {
            Take();
            return _path!;
        }
    }

    /// <summary>Makes the input now, so <see cref="Digest"/> is that of the very bytes the parser is given.</summary>
    public void Take()
    {
        if (_take is null) return;
        var taken = _take();
        _take = null;
        (Digest, _path, _held, Changed, Note) = (taken.Digest, taken._path, taken._held, taken.Changed, taken.Note);
    }

    public void Dispose() => _held?.Dispose();
}

/// <summary>The input a parse read in place changed under it.</summary>
internal sealed class GrammarChangedException() : Exception("The published Baseline changed while it was parsed.");

/// <summary>Runs <c>pangloss batch --analyses</c> over a word list; a test replays a recording instead.</summary>
internal interface IRealizesIndexBuilder
{
    /// <summary>What a cached index depends on beyond the grammar and the words: the parser build.</summary>
    string Identity { get; }

    /// <summary>
    /// Returns the grammar's digest if it can be known without spawning a parser, copying files, or mutating the cache; otherwise null.
    /// </summary>
    string? PeekDigest(string grammarPath, string cacheRoot) => BatchInvocationEvidence.DigestSource(grammarPath);

    /// <summary>
    /// Fixes the grammar one query parses: its <see cref="PreparedGrammar.Digest"/> names what the parser reads (never the texts or anything else
    /// in the project) and <see cref="PreparedGrammar.Path"/> holds the very bytes that digest stands for, which a build must be given.
    /// <paramref name="cacheRoot"/> is the index cache, where a builder may remember digests.
    /// A builder with no parser to ask (a test's recording) answers with the digest of the file's bytes and its writing system store, and the file itself.
    /// </summary>
    PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
        new(BatchInvocationEvidence.DigestSource(grammarPath), grammarPath, null);

    /// <summary>
    /// The per-word time net, in milliseconds, a build of this builder runs under (<see cref="long.MaxValue"/> for none), or null for a builder that keeps no
    /// such record. The net is a safety stop and not part of <see cref="Identity"/>; a word that timed out under a shorter net than this one is parsed again.
    /// </summary>
    long? TimeNetMs => null;

    /// <summary>False for a builder that must never run, such as a Guide render's: a missing index is then refused, not built.</summary>
    bool CanBuild => true;

    /// <summary>
    /// The effective parser key (executable digest with <c>refuse-listed-stem-guesses</c> applied for <paramref name="grammarPath"/>)
    /// matching <c>AssessmentInvocations.EvidenceJson.ExecutableBytesSha256</c>, or null when unknown.
    /// </summary>
    string? ParserKeyFor(string grammarPath) => null;

    /// <summary>The work and time limits this builder runs under, or null when unknown.</summary>
    ParseLimitsUsed? Limits => null;

    /// <summary>
    /// Parses <paramref name="words"/> with the grammar and returns the path of the <c>--analyses</c> file; the caller deletes the folder around it.
    /// <paramref name="progress"/> hears (words done, words total) while the parse runs, for a builder that can tell.
    /// </summary>
    string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken);

    /// <summary>The same parse, telling <paramref name="notice"/> when it starts again.</summary>
    string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, Action<string> notice,
        CancellationToken cancellationToken) => Build(grammarPath, words, progress, cancellationToken);
}

/// <summary>The real builder: one <c>pangloss batch</c> child process with a few threads, under the given parse limits.</summary>
internal sealed class PanGlossIndexBuilder(string executable, ParseLimitsUsed limits, bool refusesListedStemGuesses = false)
    : IRealizesIndexBuilder
{
    // The batch options that can change an answer; the time net is not one.
    private readonly string[] _answerOptions = ["--work-cap", limits.Work.ToWorkCapArgument(), "--morph-spans", "--rules-fired"];

    /// <summary>The net a timed-out word last ran under: the second pass's when there is one, else the first's.</summary>
    public long? TimeNetMs => (limits.SecondPass is { } second ? second.TimeoutMs : limits.TimeoutMs) is { } net ? net : long.MaxValue;

    public ParseLimitsUsed? Limits => limits;

    public string? ParserKeyFor(string grammarPath) =>
        ListedStemGuesses.ParserKey(ParserDigest(), refusesListedStemGuesses && ListedStemGuesses.GuessesRoots(grammarPath));

    // The variables PanGloss documents as changing which parses are found; the child gets them too.
    private static readonly string[] ParseSettingEnvironment = ["HC_RSL"];

    private static Dictionary<string, string> ParseSettings() => ParseSettingEnvironment
        .Select(name => (name, value: Environment.GetEnvironmentVariable(name))).Where(pair => pair.value is not null)
        .ToDictionary(pair => pair.name, pair => pair.value!);

    internal static bool HasParseSettingEnvironment() => ParseSettings().Values.Any(value => value.Length > 0);

    /// <summary>The parser's bytes, the batch options and the environment settings that shape an answer, so changing any rebuilds the index.</summary>
    public string Identity => _identity ??= "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        ListedStemGuesses.ParserKey(ParserDigest(), refusesListedStemGuesses) + "\n" + string.Join(' ', _answerOptions) + "\n" +
        (limits.SecondPass is { } pass ? "second-pass --work-cap " + pass.Work.ToWorkCapArgument() + "\n" : "") +
        string.Join(' ', ParseSettingEnvironment.Select(name => name + "=" + Environment.GetEnvironmentVariable(name))))));

    private string? _identity;

    private string? _parserDigest;

    private string ParserDigest() => _parserDigest ??= BatchInvocationEvidence.DigestFile(executable);

    /// <summary>
    /// A project state seen first has its grammar digest asked of <c>pangloss import --digest</c>, which writes no grammar. <c>pangloss batch</c>
    /// reads the project itself, in place when it is a published Baseline, else from a copy; a state whose digest <see cref="GrammarDigestMemo"/>
    /// remembers is not asked again. A digest the parser could not make from a whole read, or one of a project that changed meanwhile, is not
    /// remembered, and a private copy digested by itself is parsed. A grammar that is already a snapshot, or any other file, is copied into a
    /// private folder as it was read, and digested from that copy.
    /// </summary>
    public string? PeekDigest(string grammarPath, string cacheRoot)
    {
        try
        {
            var extension = Path.GetExtension(grammarPath);
            if (extension.Equals(".fwdata", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".fwbackup", StringComparison.OrdinalIgnoreCase))
            {
                var identity = SourceIdentity(grammarPath);
                return identity is null ? null : GrammarDigestMemo.Peek(cacheRoot, identity);
            }
            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!File.Exists(grammarPath))
                return null;
            using var stream = File.OpenRead(grammarPath);
            return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(grammarPath);
        if (!extension.Equals(".fwdata", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".fwbackup", StringComparison.OrdinalIgnoreCase))
            return CopiedFile(grammarPath, extension, cancellationToken);
        PreparedGrammar Deferred(string identity, string digest) =>
            new(digest, () => Unexported(grammarPath, cacheRoot, identity, digest, cancellationToken));
        var identity = SourceIdentity(grammarPath);
        if (identity is not null && GrammarDigestMemo.Read(cacheRoot, identity) is { } remembered) return Deferred(identity, remembered);
        var stamp = GrammarDigestMemo.StampOf(grammarPath);
        var (digest, whole) = DigestOf(grammarPath, cancellationToken);
        // A project saved while it was read, or read only in part, has no digest that stands for these bytes.
        if (!whole || identity is null || identity != SourceIdentity(grammarPath) || stamp != GrammarDigestMemo.StampOf(grammarPath))
            return Copied(grammarPath, cacheRoot, null, null, cancellationToken);
        GrammarDigestMemo.Write(cacheRoot, identity, digest);
        return Deferred(identity, digest);
    }

    private PreparedGrammar CopiedFile(string grammarPath, string extension, CancellationToken cancellationToken)
    {
        var held = ScratchCopies.Lend("realizes-grammar-file");
        try
        {
            var bytes = File.ReadAllBytes(grammarPath);
            var input = Path.Combine(held.Path, "grammar" + extension);
            File.WriteAllBytes(input, bytes);
            var digest = extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? DigestOf(input, cancellationToken).Digest
                : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
            return new(digest, input, held);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    // Set once a file read in place has changed, so it is then parsed from a copy.
    private bool _copyOnly;

    private static bool IsPublishedBaseline(string path) => MachineScope.FullPath(path).StartsWith(
        MachineScope.FullPath(MotifDataPaths.Baselines(RunnerOptions.ResolveRoot())) + Path.DirectorySeparatorChar, HostPaths.Comparison);

    // A published Baseline is written once, so it is parsed in place, leased against release.
    private PreparedGrammar Unexported(string projectPath, string cacheRoot, string identity, string remembered,
        CancellationToken cancellationToken)
    {
        if (!_copyOnly && IsPublishedBaseline(projectPath) &&
            AssessmentRunLock.AcquireForBaseline(projectPath, cancellationToken) is { } lease)
        {
            var stamp = GrammarDigestMemo.StampOf(projectPath);
            if (SourceIdentity(projectPath) == identity)
                return new(remembered, projectPath, lease,
                    () => _copyOnly = SourceIdentity(projectPath) != identity || stamp != GrammarDigestMemo.StampOf(projectPath));
            lease.Dispose();
        }
        return Copied(projectPath, cacheRoot, identity, remembered, cancellationToken);
    }

    // Copies read only in part, whose answers belong to the digest of that part.
    private readonly HashSet<string> _readInPart = new(HostPaths.Comparer);

    // A live project can be saved during the parse, so the parser gets a copy, digested by what it holds.
    private PreparedGrammar Copied(string projectPath, string cacheRoot, string? identity, string? remembered,
        CancellationToken cancellationToken)
    {
        ScratchFolder? folder = null;
        var kept = false;
        var unreadable = new List<string>();
        try
        {
            folder = RamScratch.LendForCopy("realizes-grammar", projectPath);
            var copy = Path.Combine(folder.Path, Path.GetFileName(projectPath));
            ScratchCopies.CopyFile(projectPath, copy);
            var store = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(projectPath))!, "WritingSystemStore"));
            if (store.Exists)
            {
                var into = Directory.CreateDirectory(Path.Combine(folder.Path, store.Name)).FullName;
                // The parser reads past a writing system it cannot open, so the copy goes without that one.
                foreach (var file in store.GetFiles("*.ldml"))
                    if (CanOpen(file.FullName, cancellationToken)) ScratchCopies.CopyFile(file.FullName, Path.Combine(into, file.Name));
                    else unreadable.Add(file.Name);
            }
            // A copy without a file has the identity and digest of a project that lacks it, so neither is remembered.
            var held = unreadable.Count == 0 ? SourceIdentity(copy) : null;
            var digest = identity is not null && held == identity ? remembered : held is null ? null : GrammarDigestMemo.Read(cacheRoot, held);
            if (digest is null)
            {
                (digest, var whole) = DigestOf(copy, cancellationToken);
                if (!whole) _readInPart.Add(copy);
                else if (held is not null) GrammarDigestMemo.Write(cacheRoot, held, digest);
            }
            var prepared = new PreparedGrammar(digest, copy, folder)
            {
                Note = unreadable.Count == 0 ? null : UnreadableNote(unreadable),
            };
            kept = true;
            return prepared;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new RealizesIndexException($"The project could not be copied to be parsed: {exception.Message}");
        }
        finally
        {
            if (!kept) folder?.Dispose();
        }
    }

    private static readonly TimeSpan SharingRetry = TimeSpan.FromSeconds(2);

    // Another program may hold a file for a moment, so a failed open is tried again before the file is left out.
    private static bool CanOpen(string path, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var opened = File.OpenRead(path);
                return true;
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) when (waited.Elapsed < SharingRetry)
            {
                cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100));
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (IOException) { return false; }
        }
    }

    private static string UnreadableNote(IReadOnlyList<string> files) =>
        $"The writing system file {string.Join(", ", files.Order(StringComparer.Ordinal).Select(file => "WritingSystemStore/" + file))} " +
        "could not be opened, so the grammar was read without it and words may parse differently. Close any program that holds " +
        "the file, or give yourself permission to read it, and run the query again.";

    private string? SourceIdentity(string projectPath) => GrammarDigestMemo.IdentityOf(projectPath, ParserDigest, ParseSettings());

    // The grammar's digest, and whether the parser read the whole of it; one that cannot say is taken for a part.
    private (string Digest, bool Whole) DigestOf(string grammarPath, CancellationToken cancellationToken) =>
        ReadGrammarDigest(executable, grammarPath, "realizes-digest", cancellationToken, ParseSettings());

    /// <summary>The grammar's digest as <c>pangloss import --digest</c> prints it, and whether it read the whole grammar.</summary>
    /// <param name="executable">The parser executable to run without a machine slot.</param>
    /// <param name="grammarPath">The project or snapshot file whose grammar is digested.</param>
    /// <param name="label">The parser invocation label.</param>
    /// <param name="cancellationToken">Cancels the parser run.</param>
    /// <param name="environmentSet">Optional environment overrides for the parser process.</param>
    /// <param name="cap">The longest the run may take; null allows a query's safety net.</param>
    internal static (string Digest, bool Whole) ReadGrammarDigest(string executable, string grammarPath, string label,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environmentSet = null,
        TimeSpan? cap = null)
    {
        var answered = Run(executable, new PanGlossRequest.ImportDigest(grammarPath) { EnvironmentSet = environmentSet },
            label, "grammar digest", cap ?? ParseRunLimits.SecondPassFallbackNet, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(answered.Output);
            var root = document.RootElement;
            var semantics = root.GetProperty("grammarDigestSemantics").GetString();
            if (semantics != PanGlossInterfaceVersions.GrammarDigestSemantics)
                throw new RealizesIndexException($"pangloss import --digest follows the rule '{semantics}', and Motif requires " +
                    $"'{PanGlossInterfaceVersions.GrammarDigestSemantics}'. Update PanGloss and Motif together.");
            var digest = root.GetProperty("grammarDigest").GetString();
            if (!GrammarDigestMemo.IsDigest(digest))
                throw new RealizesIndexException("pangloss import --digest printed no SHA-256 grammar digest.");
            return (digest!, root.GetProperty("complete").ValueKind == JsonValueKind.True);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new RealizesIndexException("pangloss import --digest printed an answer Motif cannot read: " + Tail(answered.Output));
        }
    }

    // Takes no machine slot, so a query does not wait behind a running Trial or Assess.
    private PanGlossOutcome.Completed Run(PanGlossRequest request, string label, string product, TimeSpan cap,
        CancellationToken cancellationToken) =>
        Run(executable, request, label, product, cap, cancellationToken);

    private static PanGlossOutcome.Completed Run(string executable, PanGlossRequest request, string label, string product,
        TimeSpan cap, CancellationToken cancellationToken)
    {
        PanGlossOutcome outcome;
        try
        {
            outcome = PanGlossInvoker.RunUnadmittedAsync(executable, request, label, cancellationToken, cap).GetAwaiter().GetResult();
        }
        catch (FileNotFoundException missing) { throw new RealizesIndexException(missing.Message); }
        if (outcome is PanGlossOutcome.Completed completed) return completed;
        if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        throw new RealizesIndexException(RefusalText(request, product, outcome)) { MemoryShortage = MemoryShortage(outcome) };
    }

    /// <summary>What the index says about a parser run that did not complete.</summary>
    internal static string RefusalText(PanGlossRequest request, string product, PanGlossOutcome outcome)
    {
        var command = request.Subcommand;
        return outcome switch
        {
            PanGlossOutcome.Refused refused => $"pangloss {command} exited {refused.ExitCode} and wrote no {product}. " + Tail(refused.StandardError),
            PanGlossOutcome.Incomplete { TerminationUnconfirmed: true } =>
                $"pangloss {command} was still running after it was stopped, so the cancel is not complete.",
            PanGlossOutcome.Incomplete { WordsUnparsed: true } incomplete => incomplete.Detail,
            PanGlossOutcome.Incomplete { Cause: PanGlossIncompleteCause.InvalidEvidence } incomplete => $"pangloss {command} exited 0 and wrote no {product}. " + Tail(incomplete.StandardError),
            PanGlossOutcome.MemoryLimit memory => $"pangloss {command} was stopped by the memory ceiling and wrote no result. " + memory.Kill.Describe(),
            // Only a batch can be stopped for silence, and that message names it; an import has only its deadline.
            PanGlossOutcome.TimedOut timedOut when request is not PanGlossRequest.Batch =>
                $"pangloss {command} did not finish within {timedOut.Cap.TotalSeconds:0} s, so it was stopped and wrote no result.",
            PanGlossOutcome.Unavailable { StartFailure: { } reason } => $"pangloss {command} did not start: {reason}",
            _ => outcome.Message,
        };
    }

    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
        Build(grammarPath, words, progress, _ => { }, cancellationToken);

    /// <summary>
    /// Parses in memory where there is room. A parse that memory could not hold is discarded whole and run once more on disk.
    /// </summary>
    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, Action<string> notice,
        CancellationToken cancellationToken)
    {
        RequireBatchVersion();
        if (TryMemoryFolder(words.Count) is { } memory)
        {
            try { return BuildIn(memory, grammarPath, words, progress, cancellationToken); }
            catch (Exception exception) when (ShortageOf(exception) is { } why)
            {
                notice($"{why} while the parse files were held in memory, so the parse starts again on disk.");
            }
        }
        return BuildIn(DiskFolder(), grammarPath, words, progress, cancellationToken);
    }

    // Both passes in one folder, which a failure removes with everything the parser wrote there.
    private string BuildIn(string folder, string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress,
        CancellationToken cancellationToken)
    {
        var analyses = Path.Combine(folder, "analyses.jsonl");
        var kept = false;
        try
        {
            RunBatch(grammarPath, words, limits.Work, limits.TimeoutMs, progress, folder, cancellationToken);
            // As a Trial does, the stopped words are parsed again under the second pass's limits.
            if (limits.SecondPass is { } second && StoppedWords(analyses) is { Count: > 0 } stopped)
                RunBatch(grammarPath, stopped, second.Work, second.TimeoutMs, null,
                    Directory.CreateDirectory(SecondPassFolder(analyses)).FullName, cancellationToken);
            kept = true;
            return analyses;
        }
        finally
        {
            if (!kept) DiscardBatch(analyses);
        }
    }

    private static string? ShortageOf(Exception exception) => exception switch
    {
        RealizesIndexException failed => failed.MemoryShortage,
        IOException full when NoRoom(full.Message) => MemoryFilled,
        _ => null,
    };

    private const string MemoryFilled = "Memory ran out of room";

    private static bool NoRoom(string words) =>
        PanGlossOutcome.RanOutOfRoom(words) || words.Contains("No space left on device", StringComparison.Ordinal);

    // Files in memory count against the parser's ceiling, and the system ends a process for memory by SIGKILL.
    internal static string? MemoryShortage(PanGlossOutcome outcome)
    {
        const string Stopped = "The parser was stopped for memory";
        return outcome switch
        {
            PanGlossOutcome.MemoryLimit => Stopped,
            PanGlossOutcome.Refused { TerminationSignal: 9 } => Stopped,
            PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.OutOfMemory } => Stopped,
            PanGlossOutcome.Refused refused when NoRoom(refused.StandardError) || NoRoom(refused.StandardOutput) => MemoryFilled,
            PanGlossOutcome.Unavailable unstaged when NoRoom(unstaged.Detail) => MemoryFilled,
            PanGlossOutcome.Incomplete unfinished when NoRoom(unfinished.Detail) => MemoryFilled,
            _ => null,
        };
    }

    /// <summary>The words an <c>--analyses</c> file answers as capped or timed out.</summary>
    internal static List<string> StoppedWords(string analysesPath)
    {
        var stopped = new List<string>();
        foreach (var line in Utf8Lines.Of(analysesPath))
        {
            if (Utf8Lines.IsBlank(line.Span)) continue;
            var row = BatchRow.Read(line.Span);
            if ((row.Capped || row.TimedOut) && row.Word is { } word) stopped.Add(word);
        }
        return stopped;
    }

    private void RunBatch(string grammarPath, IReadOnlyList<string> words, ParserWorkLimit work, int? wordTimeoutMs, Action<int, int>? progress,
        string folder, CancellationToken cancellationToken)
    {
        var analyses = Path.Combine(folder, "analyses.jsonl");
        using var watching = new CancellationTokenSource();
        Task? watcher = null;
        var batch = new PanGlossRequest.Batch(grammarPath, words,
            wordTimeoutMs is { } net ? TimeSpan.FromMilliseconds(net) : null, work)
        {
            CollectAnalyses = true,
            CollectMorphSpans = true,
            RefuseListedStemGuesses = refusesListedStemGuesses,
            ThreadCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            WorkDirectory = folder,
            EnvironmentSet = ParseSettings(),
            // Stopped only when silent, never for taking long.
            StallWindow = ParseRunLimits.BatchStallWindow(wordTimeoutMs),
            OnDispatched = progress is null ? null
                : (_, _) => watcher = ReportProgress(Path.Combine(folder, "out.tsv"), words, progress, watching.Token),
        };
        try
        {
            var parsed = Run(batch, "realizes-batch", "analyses", Timeout.InfiniteTimeSpan, cancellationToken);
            // A digest of a whole grammar must not take the answers of a part of it.
            if (!Path.GetExtension(grammarPath).Equals(".json", StringComparison.OrdinalIgnoreCase) && parsed.ReadInPart &&
                !_readInPart.Contains(grammarPath))
                throw new RealizesIndexException("pangloss batch could not read the project's writing systems, so its answers are not kept.");
        }
        finally
        {
            watching.Cancel();
            watcher?.GetAwaiter().GetResult();
        }
    }

    // The folders lent to builds, each held until its batch is discarded.
    private static readonly ConcurrentDictionary<string, ScratchFolder> Lent = new(HostPaths.Comparer);

    // The least parser memory ceiling that leaves the parser room for its files beside itself.
    private const ulong CeilingForMemoryFiles = 4UL << 30;

    // In memory, as a parse's files are read once and deleted; null where they belong on disk.
    private static string? TryMemoryFolder(int words)
    {
        try
        {
            if (PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small) is { } ceiling && ceiling < CeilingForMemoryFiles)
            {
                RamScratch.SweepDead();
                return null;
            }
        }
        // An unreadable setting keeps the files on disk.
        catch (PanGlossMemoryLimitSettingException)
        {
            RamScratch.SweepDead();
            return null;
        }
        if (RamScratch.TryLendForBatch(words) is not { } lent) return null;
        Lent[lent.Path] = lent;
        return lent.Path;
    }

    // Lent, so a sweep sees the owner's lock even from where this process's number means nothing.
    internal static string DiskFolder()
    {
        var lent = ScratchCopies.Lend("realizes-index");
        Lent[lent.Path] = lent;
        return lent.Path;
    }

    /// <summary>Deletes the folder around an analyses file a build returned.</summary>
    internal static void DiscardBatch(string analysesPath)
    {
        var folder = Path.GetDirectoryName(analysesPath)!;
        if (Lent.TryRemove(folder, out var lent)) lent.Dispose();
        else TryDelete(folder);
    }

    private static string SecondPassFolder(string analysesPath) => Path.Combine(Path.GetDirectoryName(analysesPath)!, "again");

    /// <summary>Where the second pass's lines are, beside the first pass's <paramref name="analysesPath"/>; the file may not exist.</summary>
    internal static string SecondPassAnalyses(string analysesPath) => Path.Combine(SecondPassFolder(analysesPath), "analyses.jsonl");

    /// <summary>Throws the typed refusal when the parser is too old to run <c>batch</c>.</summary>
    private void RequireBatchVersion()
    {
        string version;
        try { version = ParserExecutableIdentity.CheckVersion(executable).Version; }
        catch (AssessorUnavailableException exception) { throw new RealizesIndexException(exception.Message); }
        if (PanGlossInterfaceVersions.BatchVersionRefusal(version) is { } tooOld) throw new RealizesIndexException(tooOld);
    }

    // Counts the finished rows once a second and republishes them as the heartbeat.
    private static Task ReportProgress(string path, IReadOnlyList<string> words, Action<int, int> progress, CancellationToken stop)
    {
        var reader = new BatchProgressReader(words);
        return RealLane.Instance.Watch("realprog", TimeSpan.FromSeconds(1), () =>
        {
            // Republished even when no word finished, so a slow word is not a silent holder.
            var done = reader.Read(path)?.Completed ?? 0;
            try { progress(done, words.Count); } catch (Exception) { }
            return true;
        }, stop);
    }

    private static string Tail(string text) => text.Length <= 400 ? text.Trim() : "..." + text[^400..].Trim();

    internal static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A builder wrapper that cannot build, so a block with a cold index gets a refusal in place of a wait.</summary>
internal sealed class NoBuildIndexBuilder(Func<IRealizesIndexBuilder> inner) : IRealizesIndexBuilder
{
    public string Identity => inner().Identity;

    public string? PeekDigest(string grammarPath, string cacheRoot) =>
        inner().PeekDigest(grammarPath, cacheRoot);

    public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken) =>
        inner().Prepare(grammarPath, cacheRoot, cancellationToken);

    public bool CanBuild => false;

    public string? ParserKeyFor(string grammarPath) => inner().ParserKeyFor(grammarPath);

    public ParseLimitsUsed? Limits => inner().Limits;

    public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("A render never builds a parse index.");
}
