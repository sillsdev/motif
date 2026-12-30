using System.Globalization;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// A long whole-corpus batch gives its slot to a waiting run after a turn, and parses its unfinished words once it has
/// the slot again. Only a batch that keeps its finished words on disk does so, and never inside an MCP call.
/// </summary>
/// <remarks>
/// The time from giving way until the parser runs again counts against no limit. The words the parser had in hand when
/// it was stopped are parsed again. Pinned by <c>PanGlossGiveWayTests</c>.
/// </remarks>
public sealed partial class PanGlossInvoker
{
    /// <summary>The least time a run parses, after its grammar load, before it gives way.</summary>
    internal static readonly TimeSpan MinimumTurn = TimeSpan.FromMinutes(5);

    /// <summary>A turn also lasts this many of the run's own grammar loads, so that a slow load does not use it up.</summary>
    internal const int TurnInLoads = 10;

    private static readonly TimeSpan TurnCheck = TimeSpan.FromSeconds(1);

    /// <summary>Runs while the slot is still held, just before it is given up.</summary>
    internal Action? GivingWay { get; set; }

    /// <summary>Runs once a turn check has decided to stop the parser, before it does.</summary>
    internal Action? StoppingForAWaiter { get; set; }

    /// <summary>Where turns are timed when not on the ambient lane, so a test steps them and nothing else.</summary>
    internal ITimingLane? TurnLane { get; set; }

    private async Task<PanGlossOutcome> AdmitBatchAsync(PanGlossRequest.Batch batch, string label, TimeSpan cap,
        CancellationToken cancellationToken)
    {
        if (batch is not { KeepStoppedRowsIn: { } kept, CollectAnalyses: true, ArtifactDirectory: not null } ||
            PanGlossSlotWait.Waiter == PanGlossWaiter.McpCall)
            return await AdmitAsync(batch, label, cap, PanGlossJobClass.Batch, cancellationToken).ConfigureAwait(false);

        // The slot stays held between parser runs, until the finished words are known to be on disk.
        await using var lease = _queue.BeginBatchLeaseScope();
        var clock = (TurnLane ?? TimingLanes.Current).Clock;
        var told = PanGlossSlotWait.GiveWayObserver();
        var leastTurn = TestPoints.LeastTurnMilliseconds.Value is > 0 and var milliseconds
            ? TimeSpan.FromMilliseconds(milliseconds) : MinimumTurn;
        var output = InvocationOutput.Capture();
        var whole = batch;
        FinishedRows? finished = null;
        int[] remaining = [];
        ParseInputs? started = null;
        var announced = false;
        var mayGiveWay = true;
        var away = false;
        var parsed = TimeSpan.Zero;
        var artifactDirectory = batch.ArtifactDirectory;
        // Runs that can give way add up to one turn on a kept slot; screens and other parser reads do not count.
        if (_queue.HeldTurn() is { } turn && turn.Parsed >= TurnAfter(turn.Load, leastTurn) &&
            await _queue.AnotherRunWaitsSoonAsync().ConfigureAwait(false))
        {
            Tell("motif: another parse is waiting, so this one gives way to it before its next parser run.");
            await GiveWayAsync().ConfigureAwait(false);
        }
        while (true)
        {
            using var stop = new CancellationTokenSource();
            string? resumeKey = null;
            long? parsingSince = null;
            TimeSpan? load = null;
            var passedOn = false;
            IReadOnlyList<StoppedParseWord> stoppedNow = [];
            IReadOnlyList<StoppedParseWord> stoppedBefore = finished?.Stopped ?? [];
            artifactDirectory = finished is null
                ? batch.ArtifactDirectory
                : NextArtifactDirectory(batch with { ArtifactDirectory = artifactDirectory });
            var counted = _queue.HeldTurn()?.Parsed ?? TimeSpan.Zero;
            var attempt = batch with
            {
                ArtifactDirectory = artifactDirectory,
                LaneBound = stop.Token,
                WatchLane = TurnLane,
                WordsFor = inputs =>
                {
                    if (finished is null || inputs is null || inputs != started)
                    {
                        var all = batch.WordsFor?.Invoke(inputs) ?? batch.WordsIfStale?.Invoke(inputs) ?? whole.Words;
                        if (finished is { Count: > 0 })
                        {
                            using var reinstated = InvocationOutput.Reinstate(output);
                            TellDropped(all.Count);
                        }
                        whole = batch with { Words = all };
                        finished = new FinishedRows(whole);
                        remaining = [.. Enumerable.Range(0, all.Count)];
                        started = inputs;
                        announced = false;
                        stoppedBefore = [];
                    }
                    return remaining.Select(index => whole.Words[index]).ToArray();
                },
                OnResumeKey = key => resumeKey = key,
                OnDispatched = (words, executableDigest) =>
                {
                    parsingSince = clock.GetTimestamp();
                    if (away)
                    {
                        away = false;
                        using var reinstated = InvocationOutput.Reinstate(output);
                        told?.Invoke(false);
                    }
                    if (announced) return;
                    announced = true;
                    batch.OnDispatched?.Invoke(words, executableDigest);
                },
                OnProgress = batch.OnProgress is { } progress
                    ? current =>
                    {
                        stoppedNow = current.StoppedWords;
                        progress(current with
                        {
                            Completed = (finished?.Count ?? 0) + current.Completed,
                            Total = whole.Words.Count,
                            StoppedWords = [.. stoppedBefore, .. current.StoppedWords],
                        });
                    }
                    : null,
                OnPartial = batch.OnPartial is { } partial
                    ? rows =>
                    {
                        // A run stopped to give way goes on, so it has nothing to report yet.
                        if (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested) return;
                        passedOn = true;
                        partial([.. finished!.Evidence(), .. rows.Select(row => row with { Index = remaining[row.Index] })]);
                    }
                    : null,
                OnLaneStop = folder => finished?.Read(folder, remaining),
                WhileRunning = !mayGiveWay ? null : folder =>
                {
                    if (parsingSince is not { } since || !HasText(Path.Combine(folder, "out.tsv"))) return true;
                    var elapsed = clock.GetElapsedTime(since);
                    load ??= elapsed;
                    if (counted + elapsed < TurnAfter(load.Value, leastTurn) || !_queue.AnotherRunWaits()) return true;
                    // With every word's row written the run is about to end, so it is left to.
                    var done = FinishedWords(folder);
                    if (done == 0 || done >= remaining.Length) return true;
                    StoppingForAWaiter?.Invoke();
                    stop.Cancel();
                    return false;
                },
            };
            // What is left of the deadline counts parsing only, and leaves room to load the grammar again.
            var left = cap == Timeout.InfiniteTimeSpan || parsed == TimeSpan.Zero ? cap
                : cap - parsed > DefaultWallClockCap ? cap - parsed : DefaultWallClockCap;
            PanGlossOutcome outcome;
            using (away ? PanGlossSlotWait.Rejoin() : null)
                outcome = await AdmitAsync(attempt, label, left, PanGlossJobClass.Batch, cancellationToken)
                    .ConfigureAwait(false);
            if (parsingSince is { } began)
            {
                var ran = clock.GetElapsedTime(began);
                parsed += ran;
                _queue.CountTurn(ran, load);
            }
            if (finished is null) return outcome;
            if (outcome is not PanGlossOutcome.Cancelled || !stop.IsCancellationRequested ||
                cancellationToken.IsCancellationRequested)
            {
                if (finished.Count == 0) return outcome;
                if (outcome is PanGlossOutcome.Completed completed)
                    return Joined(finished, completed, remaining, "before giving way");
                if (!passedOn && finished.Evidence() is { Count: > 0 } earlier) batch.OnPartial?.Invoke(earlier);
                return outcome;
            }

            finished.Stopped = [.. stoppedBefore, .. stoppedNow];
            remaining = [.. Enumerable.Range(0, whole.Words.Count).Where(index => !finished.Has(index))];
            if (remaining.Length == 0)
            {
                // The last rows arrived while it was stopping. A result needs a parser run, so one word is parsed again.
                var last = whole.Words.Count - 1;
                finished.Remove(last);
                remaining = [last];
                mayGiveWay = false;
                continue;
            }
            // Words that could not be saved are not risked on a wait: the run keeps its slot to the end.
            if (!Saved(kept, resumeKey, finished.Indices.Select(index => whole.Words[index]).ToArray()))
            {
                mayGiveWay = false;
                continue;
            }
            Tell(string.Create(CultureInfo.InvariantCulture,
                $"motif: another parse is waiting, so this one gives way to it: {finished.Count} words finished and saved, {remaining.Length} to parse."));
            await GiveWayAsync().ConfigureAwait(false);
        }

        async ValueTask GiveWayAsync()
        {
            told?.Invoke(true);
            GivingWay?.Invoke();
            away = true;
            await _queue.YieldHeldBatchLeaseAsync().ConfigureAwait(false);
        }
    }

    // From dispatch: the load, then the longer of the least turn and what keeps loading to a tenth of the whole.
    private static TimeSpan TurnAfter(TimeSpan load, TimeSpan leastTurn)
    {
        var parsing = load * (TurnInLoads - 1);
        return load + (parsing > leastTurn ? parsing : leastTurn);
    }

    // Every kept row counts, a time-stopped one too: a later run parses it again, but this run holds its answer.
    private static bool Saved(string folder, string? key, IReadOnlyCollection<string> words)
    {
        if (key is null) return false;
        var kept = ParseResumeStore.Read(folder, key).Select(row => row.Word).ToHashSet(StringComparer.Ordinal);
        return words.All(kept.Contains);
    }

    private static bool HasText(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    // A finished word has a whole result row of five columns; a STARTED line has three.
    private static int FinishedWords(string folder)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(folder, "out.tsv"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var rows = 0;
            while (reader.ReadLine() is { } line)
                if (line.Split('\t').Length >= 5) rows++;
            return rows;
        }
        catch (IOException) { return 0; }
    }
}
