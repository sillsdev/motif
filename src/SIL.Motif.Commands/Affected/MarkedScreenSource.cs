using SIL.Motif.Commands.Queries;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Host;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Screen;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Commands.Affected;

/// <summary>
/// The marked screen backend: one <c>pangloss screen --query</c> run on the Baseline and one on the after-grammar, each answering the
/// Proposal's queries for every word, merged by word. A word is in the set unless both runs answer no.
/// </summary>
internal sealed class MarkedScreenSource(IPanGlossInvoker invoker, bool ownsInvoker = false, string? scratchRoot = null,
    bool? keepScratch = null, string? cacheDir = null, string? parserSha256 = null, string? parserPath = null) : ICostedScreenSource, IDisposable
{
    /// <summary>The pinned parser's screen, or a backend that says the parser is missing.</summary>
    public static IMarkedScreenSource Default() => PanGlossExecutable.TryLocate() is { } path
        ? new MarkedScreenSource(new PanGlossInvoker(path), ownsInvoker: true, parserSha256: ParserIdentity.KeyOf(path), parserPath: path)
        : new NoMarkedScreenSource($"{AffectedFallbacks.ScreenUnavailable}:parser-not-found");

    public void Dispose()
    {
        if (ownsInvoker && invoker is IDisposable disposable) disposable.Dispose();
    }

    private static bool KeepScratch() => MotifSettings.IsTrue(MotifSettings.KeepAffectedScreen);

    /// <summary>The name this backend gives its results.</summary>
    public const string Name = ScreenRecords.Backend;

    private static readonly UTF8Encoding Utf8 = new(false);

    public string? ParserSha256 => parserSha256;

    public string? ParserVersion => parserPath is null ? null : TrialBuildIdentity.Running(parserPath).PanglossVersion;

    public string? GrammarDigestOf(string fwDataPath)
    {
        if (parserPath is null) return null;
        try
        {
            using var prepared = new PanGlossIndexBuilder(parserPath, ParseReadLimits.For(fwDataPath, null, parserPath))
                .Prepare(fwDataPath, RealizesParseIndexCache.DefaultRoot, CancellationToken.None);
            return prepared.Digest;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or RealizesIndexException)
        {
            return null;
        }
    }

    private static string WriteWords(string scratch, IReadOnlyList<string> words)
    {
        var path = Path.Combine(scratch, "words.tsv");
        File.WriteAllText(path, string.Concat(words.Select(word => word + "\t1\n")), Utf8);
        return path;
    }

    /// <summary>
    /// Where a screen's scratch folder is made: <c>scratch/affected-screen</c> under the worker root
    /// (<c>MOTIF_WORKER_ROOT</c>, or the per-user data folder), where Motif keeps its other large files,
    /// not the system temporary folder.
    /// </summary>
    internal static string DefaultScratchRoot()
    {
        return MotifDataPaths.AffectedScreenScratch(MachineScope.FullPath(MotifDataPaths.ResolveWorkerRoot()));
    }

    /// <summary>Where PanGloss caches compiled cascade layers across runs: <c>scratch/affected-screen-cache</c> under the worker root.</summary>
    internal static string DefaultCacheDir()
    {
        return MotifDataPaths.AffectedScreenCache(MachineScope.FullPath(MotifDataPaths.ResolveWorkerRoot()));
    }

    private string? ResolveCacheDir()
    {
        if (cacheDir is not null) return string.IsNullOrWhiteSpace(cacheDir) ? null : cacheDir;
        if (scratchRoot is null) return DefaultCacheDir();
        var full = MachineScope.FullPath(scratchRoot);
        var parent = Path.GetDirectoryName(full);
        return parent is null ? MotifDataPaths.AffectedScreenCache(full) : Path.Combine(parent, Path.GetFileName(full) + "-cache");
    }

    private string MakeScratch()
    {
        var root = scratchRoot ?? DefaultScratchRoot();
        try
        {
            Directory.CreateDirectory(root);
            return Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new AffectedScratchException(
                $"The affected screen cannot write its scratch files to '{root}': {exception.Message} " +
                "Make that folder writable, with room for the screen's rows (tens of gigabytes on a large corpus), " +
                "or point MOTIF_WORKER_ROOT at a disk that has it.", exception);
        }
    }

    public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
    {
        if (input.Words.Count == 0) return new MarkedScreenRun([], [], null, "none needed", 0);
        var ownedBudget = input.Budget is null ? new AffectedBudget(AffectedBudget.DefaultTotal) : null;
        var budget = input.Budget ?? ownedBudget!;
        var startedAt = budget.ActiveElapsed;
        double Took() => Math.Max(0, (budget.ActiveElapsed - startedAt).TotalSeconds);
        var scratch = MakeScratch();
        var keep = keepScratch ?? KeepScratch();
        if (keep)
            notice($"Kept scratch at {scratch}: {MotifSettings.KeepAffectedScreen} keeps the words and queries of every Affected screen and never prunes them; delete the folder when you are done.");
        try
        {
            var wordsPath = WriteWords(scratch, input.Words);
            var spent = TimeSpan.Zero;
            var fallbacks = new List<MarkedFallback>();
            var gates = new List<MarkedEnvGate>();
            var sides = new List<IReadOnlyList<PanGlossScreenRow>>();
            foreach (var (side, grammar, after) in new[] { ("before", input.BaselinePath, false), ("after", input.AfterPath, true) })
            {
                notice($"Screening the {side} grammar for {input.Words.Count} words.");
                var left = input.CostCap - spent;
                if (left <= TimeSpan.Zero) return Whole(AffectedFallbacks.ScreenStoppedCost, Took(), null);
                var run = RunSide(side, grammar, after, input, wordsPath, scratch, keep, budget, notice, cancellationToken, left);
                spent += run.Elapsed;
                if (run.Whole is not null) return Whole(run.Whole, Took(), run.Detail);
                fallbacks.AddRange(run.Fallbacks);
                gates.AddRange(run.EnvGates);
                // A refusal makes the whole set; the other side cannot change it.
                if (run.Fallbacks.Count > 0)
                    return new MarkedScreenRun([], fallbacks, null, Name, Took()) { EnvGates = gates };
                sides.Add(run.Rows!);
            }
            return new MarkedScreenRun(Merge(input.Words, sides[0], sides[1]), fallbacks, null, Name, Took())
            { EnvGates = gates };
        }
        finally
        {
            if (!keep)
                try { Directory.Delete(scratch, recursive: true); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            ownedBudget?.Dispose();
        }
    }

    private sealed record Side(IReadOnlyList<PanGlossScreenRow>? Rows, IReadOnlyList<MarkedFallback> Fallbacks, string? Whole)
    {
        public string? Detail { get; init; }
        public IReadOnlyList<MarkedEnvGate> EnvGates { get; init; } = [];
        public TimeSpan Elapsed { get; init; }
    }

    private Side RunSide(string side, string grammar, bool after, MarkedScreenInput input, string wordsPath, string scratch, bool keep,
        AffectedBudget budget, Action<string> notice, CancellationToken cancellationToken, TimeSpan? costCap)
    {
        budget.Phase = side;
        if (budget.Exhausted)
        {
            budget.MarkExceeded(side);
            return new Side(null, [], AffectedBudget.TotalReason);
        }
        var queriesPath = Path.Combine(scratch, $"queries-{side}.json");
        var rowsPath = Path.Combine(scratch, $"rows-{side}.jsonl");
        var summaryPath = Path.Combine(scratch, $"summary-{side}.json");
        File.WriteAllText(queriesPath, QueriesFile(input.Marks, after), Utf8);
        var cap = budget.Cap(WallClockCap(input.Words.Count, input.Marks.Queries.Count()), out var boundByBudget);
        var boundByCost = costCap is { } cost && (cap == Timeout.InfiniteTimeSpan || cost < cap);
        if (boundByCost) (cap, boundByBudget) = (costCap!.Value, false);
        // The deadline stops the side in the slot wait or the parser; the invoker kills the child.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        using var admissions = PanGlossSlotWait.Collect();
        using var slotWait = budget.SlotWaitAllowance is { } allowance
            ? PanGlossSlotWait.Begin("affected screen", input.Project ?? "", allowance)
            : PanGlossSlotWait.BeginPreservingDeadline("affected screen", input.Project ?? "");
        Action<bool>? onAdmissionWait = budget.BoundSlotWait
            ? null
            : waiting =>
            {
                if (waiting)
                {
                    budget.BeginSlotWait();
                    notice($"Waiting for a PanGloss parser slot for the {side} screen.");
                }
                else
                {
                    budget.EndSlotWait();
                }
            };
        PanGlossOutcome outcome;
        var startedAt = budget.ActiveElapsed;
        var elapsed = TimeSpan.Zero;
        try
        {
            // PanGloss stops itself a grace before the kill and reports its rows.
            var request = new PanGlossRequest.Screen(grammar, wordsPath, queriesPath, rowsPath, summaryPath,
                DeadlineMs(cap == Timeout.InfiniteTimeSpan ? budget.Remaining : cap), after ? null : ResolveCacheDir())
            { KeptScratch = keep ? scratch : null, OnAdmissionWait = onAdmissionWait };
            outcome = invoker.RunAsync(request, "affected-" + side, linked.Token, cap).GetAwaiter().GetResult();
        }
        finally
        {
            if (budget.BoundSlotWait)
                budget.AddSlotWait(admissions.Entries.Aggregate(TimeSpan.Zero, (sum, entry) => sum + entry.Waited));
            budget.EndSlotWait();
            elapsed = budget.ActiveElapsed - startedAt;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        }
        if (outcome is not PanGlossOutcome.Completed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (outcome is PanGlossOutcome.Unavailable { SlotsBusy: true })
            {
                budget.MarkExceeded("slots");
                return new Side(null, [], AffectedBudget.SlotsReason) { Detail = outcome.Message };
            }
            if (budget.Token.IsCancellationRequested || (outcome is PanGlossOutcome.TimedOut && boundByBudget))
            {
                budget.MarkExceeded(side);
                return new Side(null, [], AffectedBudget.TotalReason) { Detail = $"The affected budget ({budget}) ran out during the {side} screen." };
            }
            if (outcome is PanGlossOutcome.TimedOut && boundByCost)
                return new Side(null, [], AffectedFallbacks.ScreenStoppedCost) { Elapsed = elapsed };
            if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        }
        if (outcome is not PanGlossOutcome.Completed)
            return new Side(null, [], FailureReason(side, outcome)) { Detail = outcome.Message };
        try
        {
            using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
            var root = summary.RootElement;
            var budgetStop = budget.Token.IsCancellationRequested || budget.Exhausted;
            if (StoppedReason(root) is { } stopReason && (budgetStop || stopReason == DeadlineStop || !AnyQueryRefused(root)))
            {
                if (!budgetStop && stopReason == DeadlineStop && boundByCost)
                    return new Side(null, [], AffectedFallbacks.ScreenStoppedCost) { Elapsed = elapsed };
                // Words without a row are undecided, never no; the deadline is the budget's if it bound the cap.
                if (budgetStop || (stopReason == DeadlineStop && boundByBudget)) budget.MarkExceeded(side);
                var reason = budget.Exceeded ? AffectedBudget.TotalReason
                    : stopReason == DeadlineStop ? $"{AffectedFallbacks.ScreenUnavailable}:{side}-timed-out"
                    : $"{AffectedFallbacks.ScreenUnavailable}:{side}-stopped";
                return new Side(null, [], reason) { Detail = $"The {side} screen stopped early ({stopReason}){WordsDone(root)}." };
            }
            // A stopped build carries stopReason too, so it was labelled above.
            if (root.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.Object && build.TryGetProperty("status", out var status)
                && BuildFallback(side, status, build) is { } buildFallback)
                return new Side(null, [], buildFallback);
            var refused = new List<MarkedFallback>();
            var gates = new List<MarkedEnvGate>();
            if (root.TryGetProperty("queries", out var queries) && queries.ValueKind == JsonValueKind.Object)
                foreach (var query in queries.EnumerateObject())
                {
                    if (query.Value.TryGetProperty("status", out var state) && state.GetString() == "refused")
                        refused.Add(new MarkedFallback(query.Name, side, query.Value.TryGetProperty("code", out var code) ? code.GetString() ?? "unknown" : "unknown"));
                    if (query.Value.TryGetProperty("envGate", out var gate) && gate.ValueKind == JsonValueKind.Object)
                        gates.Add(new MarkedEnvGate(query.Name, side,
                            gate.TryGetProperty("status", out var gateStatus) ? gateStatus.GetString() ?? "unknown" : "unknown",
                            gate.TryGetProperty("reason", out var gateReason) ? gateReason.GetString() : null));
                }
            // Refused rows are deleted unread.
            if (refused.Count > 0) return new Side(null, refused, null) { EnvGates = gates, Elapsed = elapsed };
            var rows = PanGlossScreenRows.Read(BoundedLines(File.ReadLines(rowsPath), budget, cancellationToken), input.Words);
            return new Side(rows, refused, null) { EnvGates = gates, Elapsed = elapsed };
        }
        catch (AffectedBudgetExceededException)
        {
            budget.MarkExceeded("rows");
            return new Side(null, [], AffectedBudget.TotalReason) { Detail = $"The affected budget ({budget}) ran out reading the {side} rows." };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ScreenRowException)
        {
            return new Side(null, [], $"{AffectedFallbacks.ScreenUnavailable}:{side}-unreadable");
        }
        finally
        {
            // Rows can be tens of gigabytes: they go once read. Kept scratch keeps the inputs.
            foreach (var path in keep ? new[] { rowsPath, summaryPath } : new[] { rowsPath, summaryPath, queriesPath })
                try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    // Rows are many; the budget and token are checked every 4096 lines.
    private static IEnumerable<string> BoundedLines(IEnumerable<string> lines, AffectedBudget budget, CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var line in lines)
        {
            if ((count++ & 0xFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (budget.Exhausted) throw new AffectedBudgetExceededException();
            }
            yield return line;
        }
    }

    /// <summary>The <c>stopReason</c> of a screen that reached the deadline Motif gave it.</summary>
    private const string DeadlineStop = "deadline";

    /// <summary>How far ahead of the kill the parser's own deadline is set: a tenth of the time, at most 5 s.</summary>
    internal static TimeSpan DeadlineGrace(TimeSpan time) => TimeSpan.FromTicks(Math.Min(time.Ticks / 10, TimeSpan.FromSeconds(5).Ticks));

    /// <summary>The <c>--deadline-ms</c> for a side that may run <paramref name="time"/>: that less <see cref="DeadlineGrace"/>, at least 1.</summary>
    internal static long DeadlineMs(TimeSpan time) => Math.Max(1L, (long)(time - DeadlineGrace(time)).TotalMilliseconds);

    // " after N of M words" when the summary says how far the run got.
    private static string WordsDone(JsonElement root) =>
        root.TryGetProperty("wordforms", out var words) && words.ValueKind == JsonValueKind.Object
        && words.TryGetProperty("done", out var done) && done.TryGetInt64(out var doneCount)
        && words.TryGetProperty("rows", out var rows) && rows.TryGetInt64(out var rowCount)
            ? $" after {doneCount} of {rowCount} words" : "";

    private static bool AnyQueryRefused(JsonElement root) =>
        root.TryGetProperty("queries", out var queries) && queries.ValueKind == JsonValueKind.Object &&
        queries.EnumerateObject().Any(query => query.Value.TryGetProperty("status", out var state) && state.GetString() == "refused");

    // An early stop (deadline or cancel) is named in the top-level stopReason; absent means it finished.
    private static string? StoppedReason(JsonElement root) =>
        root.TryGetProperty("stopReason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;

    /// <summary>The whole-side fallback for a <c>build.status</c> that is not <c>built</c>, or null when it is (no status reads as built); <c>stopped</c> never gets here because its stopReason is read first.</summary>
    internal static string? BuildFallback(string side, JsonElement status, JsonElement build)
    {
        var value = status.ValueKind == JsonValueKind.String ? status.GetString() : status.GetRawText();
        var reason = build.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;
        return value switch
        {
            "built" => null,
            "refused" => $"build-refused:{side}:{reason ?? "unknown"}",
            _ => $"build-unknown-status:{side}:{value}",
        };
    }

    private sealed class AffectedBudgetExceededException : Exception;

    /// <summary>The parser's default time limit, which every side's cap starts from.</summary>
    internal static readonly TimeSpan CapBase = PanGlossInvoker.DefaultWallClockCap;

    /// <summary>Milliseconds each word adds to a side's cap.</summary>
    internal const double CapMillisecondsPerWord = 5.0;

    /// <summary>The queries one unit of the per-word time covers; more queries than this multiply it.</summary>
    internal const int CapQueriesPerUnit = 50;

    /// <summary>
    /// The longest one side may run: <see cref="CapBase"/> plus <see cref="CapMillisecondsPerWord"/> per word, times max(1, queries / <see cref="CapQueriesPerUnit"/>).
    /// PanGloss bounds space but not time, and it answers its queries one after another, so time grows with queries times words (a replay
    /// took over 1,400 s on 154,004 words at 1,400 queries). A cap too long for a timer is none; the caller's cancellation still ends a run.
    /// </summary>
    internal static TimeSpan WallClockCap(int words, int queries)
    {
        var milliseconds = CapBase.TotalMilliseconds + CapMillisecondsPerWord * words * Math.Max(1.0, queries / (double)CapQueriesPerUnit);
        return milliseconds >= int.MaxValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
    }

    /// <summary>
    /// Why a side's run gave no answer, as a <c>screen-unavailable:&lt;side&gt;-&lt;kind&gt;</c> reason:
    /// <c>timed-out</c>, <c>memory-killed</c> (Motif's ceiling), <c>parser-killed</c> (the parser was terminated
    /// or crashed), <c>parser-oom</c> (it ran out of memory), <c>refused</c> (it exited nonzero),
    /// <c>incomplete</c> (it exited zero without writing what it promised), <c>unavailable</c> (it did not
    /// start) or <c>run-failed</c> for any other end.
    /// </summary>
    internal static string FailureReason(string side, PanGlossOutcome outcome) => $"{AffectedFallbacks.ScreenUnavailable}:{side}-" + outcome switch
    {
        PanGlossOutcome.TimedOut => "timed-out",
        PanGlossOutcome.MemoryLimit => "memory-killed",
        PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.ParserKilled } => "parser-killed",
        PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.OutOfMemory } => "parser-oom",
        PanGlossOutcome.Refused => "refused",
        PanGlossOutcome.Incomplete => "incomplete",
        PanGlossOutcome.Unavailable => "unavailable",
        _ => "run-failed",
    };

    private static string QueriesFile(AffectedMarks marks, bool after) =>
        "{\"schema\":\"pangloss.screen-queries\",\"schemaVersion\":1,\"queries\":" + marks.QueriesJson(after) + "}";

    // Maybe if a run says so, else undecided, else no; an undecided outcome voids a no unless unasked.
    internal static IReadOnlyList<MarkedWord> Merge(IReadOnlyList<string> words, IReadOnlyList<PanGlossScreenRow> before, IReadOnlyList<PanGlossScreenRow> after)
    {
        var merged = new MarkedWord[words.Count];
        for (var at = 0; at < merged.Length; at++)
        {
            var pair = new[] { before[at], after[at] }.Select(row =>
                row.Outcome == ScreenOutcomes.Undecided && row.Affected == MarkedAnswers.No && row.Reason != PanGlossScreenRows.NotAskedReason
                    ? row with { Affected = MarkedAnswers.Undecided }
                    : row).ToArray();
            var uses = pair.SelectMany(row => row.Uses).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var differs = !string.Equals(pair[0].Affected, pair[1].Affected, StringComparison.Ordinal);
            if (pair.Any(row => row.Affected == MarkedAnswers.Maybe))
                merged[at] = new MarkedWord(words[at], MarkedAnswers.Maybe, uses, null, ScreenDiffers: differs);
            else if (pair.Any(row => row.Affected == MarkedAnswers.Undecided))
                merged[at] = new MarkedWord(words[at], MarkedAnswers.Undecided, [],
                    pair.Where(row => row.Affected == MarkedAnswers.Undecided)
                        .Select(row => row.QueryReason ?? row.Reason).FirstOrDefault()
                    ?? PanGlossScreenRows.NoRowReason,
                    ScreenDiffers: differs);
            else merged[at] = new MarkedWord(words[at], MarkedAnswers.No, [], null, ScreenDiffers: differs);
        }
        return merged;
    }

    private static MarkedScreenRun Whole(string reason, double seconds, string? detail) =>
        new([], [], reason, Name, seconds) { FailureDetail = detail };
}

/// <summary>The screen's scratch folder cannot be made; the message names the folder and the fix.</summary>
internal sealed class AffectedScratchException(string message, Exception inner) : IOException(message, inner);
