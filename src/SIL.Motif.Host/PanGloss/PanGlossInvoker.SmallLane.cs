using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Timing;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// A batch in the small lane holds it for a bounded time and under a small memory ceiling. One that passes either is
/// stopped, and the words it had not finished run as whole-corpus work under the same limits. Its finished words are
/// joined to theirs only when both parts had equal <see cref="ParseInputs"/>; otherwise every word is parsed again.
/// </summary>
public sealed partial class PanGlossInvoker
{
    private async Task<PanGlossOutcome> RunSmallBatchAsync(PanGlossRequest.Batch batch, string label, TimeSpan cap,
        TimeSpan? wallClockCap, CancellationToken cancellationToken)
    {
        var lane = TimingLanes.Current;
        using var bound = new CancellationTokenSource();
        IDisposable? timer = null;
        var finished = new FinishedRows(batch);
        var held = false;
        var dispatched = false;
        ParseInputs? started = null;
        PanGlossOutcome first;
        try
        {
            var attempt = batch with
            {
                LaneBound = bound.Token,
                OnLaneStop = folder => finished.Read(folder),
                WordsFor = inputs =>
                {
                    if (batch.WordsIfStale?.Invoke(inputs) is { } all)
                    {
                        batch = batch with { Words = all };
                        finished = new FinishedRows(batch);
                    }
                    started = inputs;
                    return batch.Words;
                },
                OnDispatched = (words, executableDigest) =>
                {
                    dispatched = true;
                    batch.OnDispatched?.Invoke(words, executableDigest);
                },
            };
            first = await AdmitAsync(attempt, label, cap,
                PanGlossJobClass.Small, cancellationToken, () =>
                {
                    held = true;
                    timer = lane.After(_queue.SmallLaneBound, bound.Cancel);
                }).ConfigureAwait(false);
        }
        finally { timer?.Dispose(); }
        if (!held || cancellationToken.IsCancellationRequested || LeftSmallLane(first, bound.IsCancellationRequested, dispatched) is not { } why) return first;

        var remaining = Enumerable.Range(0, batch.Words.Count).Where(index => !finished.Has(index)).ToArray();
        if (remaining.Length == 0)
        {
            finished.Clear();
            remaining = Enumerable.Range(0, batch.Words.Count).ToArray();
        }
        var done = batch.Words.Count - remaining.Length;
        IReadOnlyList<StoppedParseWord> stoppedBefore = done == 0 ? [] : finished.KeptStopped();
        ParseWordTiming? slowestBefore = done == 0 ? null : finished.KeptSlowest();
        TellLaneMove(why, done, remaining.Length);
        var output = InvocationOutput.Capture();
        var unfinished = remaining.Select(index => batch.Words[index]).ToArray();
        ParseInputs? resumed = null;
        var rest = batch with
        {
            ArtifactDirectory = NextArtifactDirectory(batch),
            Words = unfinished,
            WordsFor = done == 0 ? null : inputs =>
            {
                resumed = inputs;
                var all = batch.WordsIfStale?.Invoke(inputs);
                if (all is null && started is not null && started == inputs) return unfinished;
                done = 0;
                stoppedBefore = [];
                slowestBefore = null;
                if (all is not null) batch = batch with { Words = all };
                else
                {
                    using var scope = InvocationOutput.Reinstate(output);
                    TellDropped(batch.Words.Count);
                }
                return batch.Words;
            },
            OnProgress = batch.OnProgress is { } progress
                ? current => progress(current with
                {
                    Completed = done + current.Completed,
                    Total = batch.Words.Count,
                    StoppedWords = stoppedBefore.Count == 0 ? current.StoppedWords
                        : current.StoppedWords.Count == 0 ? stoppedBefore
                        : [.. stoppedBefore, .. current.StoppedWords],
                    SlowestWord = BatchProgressReader.PickSlowest(slowestBefore, current.SlowestWord),
                })
                : null,
        };
        PanGlossRequest next = rest;
        if (Prepare(ref next, label, wallClockCap, out _) is { } early) return early;
        // The whole batch's deadline, as every word may have to be parsed again.
        var outcome = await AdmitBatchAsync((PanGlossRequest.Batch)next, label, cap, cancellationToken)
            .ConfigureAwait(false);
        if (done == 0 || outcome is not PanGlossOutcome.Completed completed) return outcome;
        // A run that stages no evidence has no check of its own that its files held still until it ended.
        var effectiveRefused = RefusesListedStemGuesses &&
            (batch.ParsedGrammar is not { } grammar || ListedStemGuesses.GuessesRoots(grammar));
        if (batch.ArtifactDirectory is null && ParseInputs.TryRead(_executable!, batch, effectiveRefused) != resumed)
        {
            TellDropped(batch.Words.Count);
            return await AdmitBatchAsync(batch, label, cap, cancellationToken).ConfigureAwait(false);
        }
        return Joined(finished, completed, remaining, "in the small lane");
    }

    // A stuck folder from an earlier run (e.g. an open handle on Windows) must not block the moved run.
    private static string? NextArtifactDirectory(PanGlossRequest.Batch batch)
    {
        if (batch.ArtifactDirectory is not { } current || !Directory.Exists(current))
            return batch.ArtifactDirectory;
        if (batch.FreshArtifactDirectory is { } allocate)
            return allocate();
        var full = MachineScope.FullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full) ?? full;
        string candidate;
        do candidate = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        while (Directory.Exists(candidate));
        return candidate;
    }

    private static PanGlossOutcome Joined(FinishedRows finished, PanGlossOutcome.Completed completed,
        IReadOnlyList<int> remaining, string where)
    {
        try { return finished.Merge(completed, remaining); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException)
        {
            completed.ArtifactLease?.Dispose();
            return new PanGlossOutcome.Incomplete(
                $"The words finished {where} could not be joined to the rest: " + exception.Message,
                completed.StandardError)
            { Cause = PanGlossIncompleteCause.Infrastructure };
        }
    }

    // Why the words belong in the whole-corpus lane, or null when the outcome stands.
    private string? LeftSmallLane(PanGlossOutcome outcome, bool boundReached, bool dispatched) => outcome switch
    {
        PanGlossOutcome.Cancelled when boundReached => string.Create(CultureInfo.InvariantCulture,
            $"held the small parser lane for {_queue.SmallLaneBound.TotalMinutes:0.#} minutes"),
        // A probe that ran out of memory before the batch started is the run's failure, not the lane's.
        PanGlossOutcome.MemoryLimit or
            PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.OutOfMemory }
            when dispatched && PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Small) !=
                PanGlossMemoryLimit.FromEnvironment(PanGlossJobClass.Batch)
            => "needed more memory than the small parser lane allows",
        _ => null,
    };

    private static void TellLaneMove(string why, int done, int remaining) => Tell(string.Create(CultureInfo.InvariantCulture,
        $"motif: the parse {why}, so it goes on in the whole-corpus lane: {done} words finished, {remaining} to parse."));

    internal static void TellDropped(int words) => Tell(string.Create(CultureInfo.InvariantCulture,
        $"motif: the parser or the project changed or could not be read, so all {words} words are parsed again."));

    private static void Tell(string line)
    {
        if (InvocationOutput.Capture() is null) Trace.TraceInformation(line);
        else InvocationOutput.Notice(NoticeKinds.Info, line);
    }

    /// <summary>The words a stopped batch finished: a whole result row and, when asked for, its analyses.</summary>
    private sealed class FinishedRows(PanGlossRequest.Batch batch)
    {
        private readonly Dictionary<int, (string Tsv, string? Analysis)> _rows = [];
        private readonly Dictionary<int, (StoppedParseWord? Stopped, ParseWordTiming? Timing)> _meta = [];

        internal bool Has(int index) => _rows.ContainsKey(index);

        internal int Count => _rows.Count;

        internal IEnumerable<int> Indices => _rows.Keys;

        /// <summary>The finished words a limit stopped, for progress to go on naming them.</summary>
        internal IReadOnlyList<StoppedParseWord> Stopped { get; set; } = [];

        internal IReadOnlyList<StoppedParseWord> KeptStopped() =>
            _meta.OrderBy(pair => pair.Key).Select(pair => pair.Value.Stopped).OfType<StoppedParseWord>().ToArray();

        internal ParseWordTiming? KeptSlowest()
        {
            ParseWordTiming? slowest = null;
            foreach (var pair in _meta.OrderBy(item => item.Key))
                slowest = BatchProgressReader.PickSlowest(slowest, pair.Value.Timing);
            return slowest;
        }

        internal void Clear()
        {
            _rows.Clear();
            _meta.Clear();
        }

        internal void Remove(int index)
        {
            _rows.Remove(index);
            _meta.Remove(index);
            // A word parsed again is named by its new run alone.
            Stopped = [.. Stopped.Where(stopped => stopped.Word != batch.Words[index])];
        }

        /// <summary>
        /// Adds the rows a stopped run finished. <paramref name="positions"/> gives each of the run's words its place
        /// in this batch, when it ran only some of them.
        /// </summary>
        internal void Read(string folder, IReadOnlyList<int>? positions = null)
        {
            var read = new Dictionary<int, (string Tsv, string? Analysis)>();
            var meta = new Dictionary<int, (StoppedParseWord? Stopped, ParseWordTiming? Timing)>();
            var count = positions?.Count ?? batch.Words.Count;
            try
            {
                var analyses = new Dictionary<int, string>();
                var analysesPath = Path.Combine(folder, "analyses.jsonl");
                if (batch.CollectAnalyses && File.Exists(analysesPath))
                    foreach (var line in TerminatedLines(File.ReadAllText(analysesPath)))
                    {
                        if (BatchNotParsed.TryReadNotParsedLine(line, out _)) return;
                        if (IndexOf(line) is { } index) analyses[index] = line;
                    }
                var tsvPath = Path.Combine(folder, "out.tsv");
                if (!File.Exists(tsvPath)) return;
                int? parserWorkColumn = null;
                foreach (var line in TerminatedLines(File.ReadAllText(tsvPath)))
                {
                    var header = line.Split('\t');
                    if (header is ["index" or "idx", "word", ..])
                    {
                        parserWorkColumn = BatchProgressReader.ParserWorkColumn(header);
                        continue;
                    }
                    if (ResultRow(line) is not { } row || row.Index >= count) continue;
                    var place = positions?[row.Index] ?? row.Index;
                    if (row.Columns[1] != batch.Words[place]) continue;
                    if (row.Columns[3] == "NOTPARSED")
                    {
                        Clear();
                        return;
                    }
                    row.Columns[0] = place.ToString(CultureInfo.InvariantCulture);
                    var tsv = string.Join('\t', row.Columns);
                    if (!batch.CollectAnalyses)
                    {
                        read[place] = (tsv, null);
                        meta[place] = RowMeta(batch.Words[place], row.Columns, parserWorkColumn);
                    }
                    else if (analyses.TryGetValue(row.Index, out var analysis))
                    {
                        read[place] = (tsv, ParseResumeStore.RewriteAnalysisIndex(analysis, place));
                        meta[place] = RowMeta(batch.Words[place], row.Columns, parserWorkColumn);
                    }
                }
            }
            // What cannot be read is parsed again.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return;
            }
            foreach (var (place, row) in read) _rows[place] = row;
            foreach (var (place, item) in meta) _meta[place] = item;
        }

        private static (StoppedParseWord? Stopped, ParseWordTiming? Timing) RowMeta(
            string word, string[] columns, int? parserWorkColumn)
        {
            if (!double.TryParse(columns[PanGlossInterfaceVersions.BatchTsvElapsedMsColumn], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var elapsed) || !double.IsFinite(elapsed) || elapsed < 0)
                return (null, null);
            var work = BatchProgressReader.ParserWorkOf(columns, parserWorkColumn);
            var timing = new ParseWordTiming(word, elapsed) { ParserWork = work };
            var status = columns[PanGlossInterfaceVersions.BatchTsvStatusColumn];
            var stopped = BatchProgressReader.IsStoppedStatus(status)
                ? new StoppedParseWord(word, status, elapsed) { ParserWork = work }
                : null;
            return (stopped, timing);
        }

        /// <summary>The finished words' morphology, for a caller that keeps what an interrupted run parsed.</summary>
        internal List<SIL.Motif.Contract.Responses.ParseWordEvidence> Evidence()
        {
            var evidence = new List<SIL.Motif.Contract.Responses.ParseWordEvidence>();
            var guidPool = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (index, row) in _rows.OrderBy(pair => pair.Key))
            {
                if (row.Analysis is null) continue;
                try
                {
                    if (SIL.Motif.Host.Parser.ParseMorphEvidence.Deserialize(row.Analysis) is { } word)
                    {
                        var kept = SIL.Motif.Host.Parser.ParseMorphEvidence.ValidateAndInternRow(
                            word, index, word.Word, guidPool);
                        var memory = row.Tsv.Split('\t')[PanGlossInterfaceVersions.BatchTsvStatusColumn] == "MEMCAP";
                        evidence.Add(memory ? kept with { MemoryCapped = true } : kept);
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidDataException
                    or NotSupportedException) { }
            }
            return evidence;
        }

        /// <summary>Writes the finished rows into the rest's result, in the whole batch's word order.</summary>
        internal PanGlossOutcome.Completed Merge(PanGlossOutcome.Completed rest, IReadOnlyList<int> remaining)
        {
            var output = rest.Output.Length == 0 ? rest.Output : MergeTsv(rest.Output, remaining);
            var morphology = rest.MorphologyOutput is { } text ? MergeAnalyses(text, remaining) : null;
            var evidence = rest.BatchEvidence;
            if (batch.WorkDirectory is { } folder)
            {
                Rewrite(Path.Combine(folder, "out.tsv"), text => MergeTsv(text, remaining));
                if (batch.CollectAnalyses)
                    Rewrite(Path.Combine(folder, "analyses.jsonl"), text => MergeAnalyses(text, remaining));
            }
            else if (evidence is not null)
            {
                Rewrite(evidence.TsvPath!, text => MergeTsv(text, remaining));
                if (evidence.AnalysesPath is { } analysesPath)
                    Rewrite(analysesPath, text => MergeAnalyses(text, remaining));
                File.WriteAllLines(evidence.WordsPath!, batch.Words);
                evidence = evidence with
                {
                    WordsSha256 = BatchInvocationEvidence.DigestFile(evidence.WordsPath!),
                    TsvSha256 = BatchInvocationEvidence.DigestFile(evidence.TsvPath!),
                    AnalysesSha256 = evidence.AnalysesPath is { } path ? BatchInvocationEvidence.DigestFile(path) : null,
                };
            }
            return rest with { Output = output, MorphologyOutput = morphology, BatchEvidence = evidence };
        }

        private static void Rewrite(string path, Func<string, string> merge) =>
            File.WriteAllText(path, merge(File.ReadAllText(path)), new UTF8Encoding(false));

        private string MergeTsv(string fresh, IReadOnlyList<int> remaining)
        {
            var lines = new SortedDictionary<int, string>();
            foreach (var (index, row) in _rows) lines[index] = row.Tsv;
            foreach (var line in TerminatedLines(fresh))
                if (ResultRow(line) is { } row && row.Index < remaining.Count)
                {
                    row.Columns[0] = remaining[row.Index].ToString(CultureInfo.InvariantCulture);
                    lines[remaining[row.Index]] = string.Join('\t', row.Columns);
                }
            return Whole(lines);
        }

        private string MergeAnalyses(string fresh, IReadOnlyList<int> remaining)
        {
            var lines = new SortedDictionary<int, string>();
            foreach (var (index, row) in _rows)
                if (row.Analysis is { } analysis) lines[index] = analysis;
            foreach (var line in TerminatedLines(fresh))
                if (IndexOf(line) is { } index && index < remaining.Count)
                    lines[remaining[index]] = ParseResumeStore.RewriteAnalysisIndex(line, remaining[index]);
            return Whole(lines);
        }

        private string Whole(SortedDictionary<int, string> lines) => lines.Count == batch.Words.Count
            ? string.Concat(lines.Values.Select(line => line + "\n"))
            : throw new InvalidDataException($"{lines.Count} of {batch.Words.Count} words have a row.");

        // A line with no newline was cut off with the process.
        private static IEnumerable<string> TerminatedLines(string text) => text.Split('\n').SkipLast(1)
            .Select(line => line.TrimEnd('\r').TrimStart('\uFEFF')).Where(line => line.Length > 0);

        // The STARTED line a serial run writes before each word has three columns, so it is not a result.
        private static (int Index, string[] Columns)? ResultRow(string line)
        {
            var columns = line.Split('\t');
            return columns.Length >= 5 &&
                int.TryParse(columns[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    ? (index, columns) : null;
        }

        private static int? IndexOf(string analysis)
        {
            try
            {
                using var document = JsonDocument.Parse(analysis);
                return document.RootElement.TryGetProperty("index", out var index) && index.TryGetInt32(out var value) &&
                    value >= 0 ? value : null;
            }
            catch (JsonException) { return null; }
        }
    }
}
