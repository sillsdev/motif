using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// Asks <c>pangloss screen</c>, with no marked queries, about the words a Trial's first pass left unfinished, on the grammar that pass
/// measured. Only its sound "no" settles a word (HermitCrab has 0 readings for it); "yes" and "undecided" never do.
/// </summary>
/// <remarks>
/// A screen that fails (refused build, guess-roots not off, killed, timed out, unreadable rows) answers undecided for every word and
/// says why in <see cref="SecondPassScreen.Failure"/>; the caller then parses every unfinished word again. Its scratch files live in
/// a folder the assessment store owns and are deleted once read.
/// </remarks>
internal static class SecondPassScreener
{
    /// <summary>The reason code the screen gives a "no" that only means the character table cannot segment the word.</summary>
    internal const string InvalidShapeReason = "shape.invalid";

    /// <summary>The reason code for a grammar with GuessRoots on.</summary>
    internal const string GuessRootsReason = "construct.guess-roots";

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Milliseconds each word adds to the screen's wall-clock cap.</summary>
    internal const double CapMillisecondsPerWord = 5.0;

    internal static TimeSpan WallClockCap(int words)
    {
        var milliseconds = PanGlossInvoker.DefaultWallClockCap.TotalMilliseconds + CapMillisecondsPerWord * words;
        return milliseconds >= int.MaxValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(milliseconds);
    }

    /// <summary>One screened word.</summary>
    internal sealed record Row(int Index, string Word, string Outcome, string? Reason);

    /// <summary>The words settled by "no", and how the rest were answered.</summary>
    internal sealed record Result(IReadOnlyList<(int Index, string Word)> Settled, SecondPassScreen Record);

    internal static async Task<Result> RunAsync(IPanGlossInvoker invoker, IAssessorCachePathResolver paths, string grammarPath,
        string grammarSha256, IReadOnlyList<(int Index, string Word)> words, TrialLimits secondPass, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        Result Failed(string reason) => new([], new SecondPassScreen(words.Count, 0, 0, words.Count,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, secondPass.PerWordParserWorkLimit, string.Empty) { Failure = reason });

        if (!File.Exists(grammarPath) || BatchInvocationEvidence.DigestSource(grammarPath) != grammarSha256) return Failed("source-changed");
        var scratch = paths.DirectoryFor(Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(scratch);
            var wordsPath = Path.Combine(scratch, "screen-words.tsv");
            var rowsPath = Path.Combine(scratch, "screen-rows.jsonl");
            var summaryPath = Path.Combine(scratch, "screen-summary.json");
            await File.WriteAllTextAsync(wordsPath, string.Concat(words.Select(item => item.Word + "\t1\n")), Utf8, cancellationToken)
                .ConfigureAwait(false);
            var outcome = await invoker.RunAsync(new PanGlossRequest.Screen(grammarPath, wordsPath, null, rowsPath, summaryPath) { FollowGrammarGuessRoots = true },
                "assess:second-pass-screen", cancellationToken, WallClockCap(words.Count)).ConfigureAwait(false);
            if (outcome is PanGlossOutcome.Cancelled) throw new OperationCanceledException(cancellationToken);
            if (outcome is not PanGlossOutcome.Completed) return Failed(FailureReason(outcome));
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(summaryPath, cancellationToken).ConfigureAwait(false));
            var root = summary.RootElement;
            // With no --guess flag a guessing grammar is refused.
            if (root.TryGetProperty("build", out var build) && build.TryGetProperty("status", out var status) && status.GetString() == "refused")
            {
                var reason = build.TryGetProperty("reason", out var why) ? why.GetString() : "unknown";
                return Failed(reason == GuessRootsReason ? "guess-roots-on" : "screen-build-refused:" + reason);
            }
            if (!(root.TryGetProperty("guessRoots", out var guess) && guess.ValueKind == JsonValueKind.Object &&
                  guess.TryGetProperty("effective", out var effective) && effective.ValueKind == JsonValueKind.False))
                return Failed("guess-roots-on");
            var rows = Read(await File.ReadAllLinesAsync(rowsPath, cancellationToken).ConfigureAwait(false), words);
            var settled = rows.Where(row => row.Outcome == "no" && row.Reason != InvalidShapeReason).ToArray();
            var yes = rows.Count(row => row.Outcome == "yes");
            var record = new SecondPassScreen(words.Count, settled.Length, yes, words.Count - settled.Length - yes,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, secondPass.PerWordParserWorkLimit,
                string.Join('\n', settled.Select(row => row.Index.ToString(CultureInfo.InvariantCulture) + "\t" + row.Word)));
            return new Result(settled.Select(row => (row.Index, row.Word)).ToArray(), record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or FormatException or
            InvalidDataException)
        {
            return Failed("screen-unreadable:" + exception.Message);
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Reads the <c>screen-row</c> lines for <paramref name="words"/> (one row per word by position); a word with no row is undecided.
    /// A row whose echoed wordform is not the word sent, or that repeats an index, is refused whole.
    /// </summary>
    internal static IReadOnlyList<Row> Read(IEnumerable<string> lines, IReadOnlyList<(int Index, string Word)> words)
    {
        var read = new Row?[words.Count];
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            if (row.ValueKind != JsonValueKind.Object || row.GetProperty("type").GetString() != "screen-row")
                throw new InvalidDataException("A screen row is not a screen-row.");
            var at = row.GetProperty("index").GetInt32();
            if (at < 0 || at >= words.Count) throw new InvalidDataException($"A screen row's index {at} is outside the {words.Count} words sent.");
            var echoed = row.GetProperty("wordform").GetString();
            if (!string.Equals(echoed, words[at].Word, StringComparison.Ordinal))
                throw new InvalidDataException($"A screen row for index {at} echoes '{echoed}', not the word sent.");
            var outcome = row.GetProperty("outcome").GetString();
            if (outcome is not ("yes" or "no" or "undecided")) throw new InvalidDataException($"A screen row's outcome '{outcome}' is not yes, no or undecided.");
            if (read[at] is not null) throw new InvalidDataException($"A screen row repeats index {at}.");
            var reason = row.TryGetProperty("reason", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
            read[at] = new Row(words[at].Index, words[at].Word, outcome, reason);
        }
        return read.Select((row, at) => row ?? new Row(words[at].Index, words[at].Word, "undecided", "no-row")).ToArray();
    }

    /// <summary>Why a screen run gave no answer, as <c>screen-&lt;kind&gt;</c>.</summary>
    internal static string FailureReason(PanGlossOutcome outcome) => "screen-" + outcome switch
    {
        PanGlossOutcome.TimedOut => "timed-out",
        PanGlossOutcome.MemoryLimit => "memory-killed",
        PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.ParserKilled } => "parser-killed",
        PanGlossOutcome.Refused { FailureCategory: JobFailureCategory.OutOfMemory } => "parser-oom",
        PanGlossOutcome.Refused => "refused",
        PanGlossOutcome.Incomplete => "incomplete",
        PanGlossOutcome.Unavailable => "unavailable",
        _ => "run-failed",
    } + ": " + outcome.Message;
}
