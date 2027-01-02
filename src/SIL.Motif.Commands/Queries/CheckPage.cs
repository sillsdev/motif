using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Queries;

/// <summary>Builds the one-screen plain-words summary page for <c>check</c>.</summary>
public static class CheckPage
{
    private const int DecisionsShown = 3;
    private const string FullReportPointer = "See details below or rerun with --json.";

    /// <summary>Builds a <see cref="CheckPageSummary"/> capped to <see cref="ShortPageLines.MostLines"/> lines.</summary>
    public static CheckPageSummary Build(CheckResponse check, IReadOnlyDictionary<string, long>? usesByWordFormD = null)
    {
        ArgumentNullException.ThrowIfNull(check);
        var decisions = new List<CheckPageDecision>();

        // 1. Losses first.
        if (check.StoppedParsing.Total > 0)
        {
            var top = FormatTopWord(check.StoppedParsing.Rows.Select(r => r.Word), usesByWordFormD);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Words(check.StoppedParsing.Total)} stopped parsing{top}. Fix the Draft or check if they are misprints.",
                [new CheckPageAnswer("Inspect", "See 'Words that stopped parsing' below.")]));
        }
        if (check.LostApproved.Total > 0)
        {
            var top = FormatTopWord(check.LostApproved.Rows.Select(r => r.Word), usesByWordFormD);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Words(check.LostApproved.Total)} lost an approved reading{top}. Fix the Draft or verify the approval.",
                [new CheckPageAnswer("Inspect", "See 'Words that lost an approved reading' below.")]));
        }
        if (check.UnlistedGold is { Losses.Count: > 0 } unlistedGold)
        {
            var top = FormatTopWord(unlistedGold.Losses.Select(r => r.Word), usesByWordFormD: null);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Words(unlistedGold.Losses.Count)} unlisted gold/approved word(s) lost a reading{top}. Fix the Draft or expect a Trial hold.",
                [new CheckPageAnswer("Inspect", "See 'Unlisted gold/approved words' below.")]));
        }
        if (check.Never.Parsing.Count > 0)
        {
            var top = FormatTopWord(check.Never.Parsing.Select(r => r.Word), usesByWordFormD);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Number(check.Never.Parsing.Count)} never-form(s) now parse{top}. Tighten the Draft so they stay rejected.",
                [new CheckPageAnswer("Inspect", "See 'Never-forms' below.")]));
        }
        if (check.NegativeSetConflicts is { Total: > 0 } conflicts)
        {
            var top = FormatTopWord(conflicts.Rows.Select(r => r.Word), usesByWordFormD);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Words(conflicts.Total)} gained readings in a negative review word set{top}.",
                [new CheckPageAnswer("Fix", "Change the Draft, or correct the negative word list.")]));
        }

        // 2. Dropped grammar and holds / incomplete next.
        if (check.DroppedGrammar is { Introduced.Count: > 0 } dropped)
        {
            var count = dropped.Introduced.Count + dropped.OmittedFindings;
            decisions.Add(new CheckPageDecision(
                $"PanGloss dropped {ShortPageLines.Number(count)} grammar item(s) because of this Draft.",
                [new CheckPageAnswer("Inspect", "See 'Grammar the parser drops' below.")]));
        }
        if (check.Doubled.Total > 0)
        {
            var top = FormatTopWord(check.Doubled.Rows.Select(r => r.Word), usesByWordFormD);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Words(check.Doubled.Total)} gained a second reading a Trial would hold{top}.",
                [new CheckPageAnswer("Inspect", "See 'Words with a further reading a Trial would hold' below.")]));
        }
        else if (check.Hold is { Length: > 0 } hold)
        {
            decisions.Add(new CheckPageDecision(
                $"A Trial of this Draft would hold: {ShortPageLines.Cut(hold, 140)}",
                [new CheckPageAnswer("Inspect", "See 'Held:' below.")]));
        }
        if (check.Unknown.Total > 0)
        {
            var top = FormatTopWord(check.Unknown.Rows.Select(r => r.Word), usesByWordFormD);
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Words(check.Unknown.Total)} could not be measured completely{top}.",
                [new CheckPageAnswer("Inspect", "See 'Unknown, in neither list above' below.")]));
        }
        if (check.Never.Judged < check.Never.Named)
        {
            var unjudged = check.Never.Named - check.Never.Judged;
            decisions.Add(new CheckPageDecision(
                $"{ShortPageLines.Number(unjudged)} never-form(s) could not be judged.",
                [new CheckPageAnswer("Inspect", "See 'Never-forms' below.")]));
        }

        var shownDecisions = decisions.Take(DecisionsShown).ToArray();
        var heading = decisions.Count switch
        {
            0 => "Nothing needs you.",
            1 => "One decision for you.",
            var n => $"{ShortPageLines.Number(n)} decisions for you.",
        };

        var changes = new List<(long SortUses, long SortWords, string Line)>();
        void AddChange(string label, IEnumerable<string> words, int total)
        {
            if (total <= 0) return;
            var wordList = words.ToArray();
            var totalUses = SumUses(wordList, usesByWordFormD, total);
            var top = FormatTopWord(wordList, usesByWordFormD);
            var line = $"{ShortPageLines.Words(total)} {label} ({ShortPageLines.Used(totalUses)}).{top}";
            changes.Add((totalUses ?? -1L, total, line));
        }

        AddChange("can no longer be read", check.StoppedParsing.Rows.Select(r => r.Word), check.StoppedParsing.Total);
        AddChange("lose an approved reading", check.LostApproved.Rows.Select(r => r.Word), check.LostApproved.Total);
        AddChange("lose another reading", check.Lost.Rows.Select(r => r.Word), check.Lost.Total);
        if (check.AllomorphChanges is { Total: > 0 } allo)
        {
            var example = allo.Rows.Count > 0 ? $" e.g. \"{ShortPageLines.Cut(allo.Rows[0].ExampleWord, 24)}\"" : "";
            var wordCount = allo.Rows.Sum(r => (long)r.Count);
            changes.Add((-1L, wordCount,
                $"{ShortPageLines.Words(wordCount)} changed only an affix allomorph (not a lost reading).{example}"));
        }
        if (check.SenseReduced is { Total: > 0 } senseReduced)
        {
            var example = senseReduced.Rows.Count > 0 ? $" e.g. \"{ShortPageLines.Cut(senseReduced.Rows[0].ExampleWord, 24)}\"" : "";
            var wordCount = senseReduced.Rows.Sum(r => (long)r.Count);
            changes.Add((-1L, wordCount,
                $"{ShortPageLines.Words(wordCount)} narrowed unresolved stem senses (not a lost reading).{example}"));
        }
        AddChange("keep the same reading with another form", check.SameReading.Rows.Select(r => r.Word), check.SameReading.Total);
        AddChange("gain another reading", check.Gained.Rows.Select(r => r.Word), check.Gained.Total);
        AddChange("gain a second reading a Trial would hold", check.Doubled.Rows.Select(r => r.Word), check.Doubled.Total);
        AddChange("have no reading before or after", check.NoReading.Rows, check.NoReading.Total);

        var orderedChanges = changes
            .OrderByDescending(item => item.SortUses)
            .ThenByDescending(item => item.SortWords)
            .ThenBy(item => item.Line, StringComparer.Ordinal)
            .Select(item => item.Line)
            .ToList();

        if (orderedChanges.Count == 0)
            orderedChanges.Add(check.Words == 0 ? "No words were checked." : "No word's readings changed.");

        // 3. Informational diagnostics (each omitted when absent).
        if (check.UnmarkedVariants is { Total: > 0 } unmarked && unmarked.Rows.Count > 0)
        {
            var first = unmarked.Rows[0];
            orderedChanges.Add(
                $"Unmarked variants (info): {ShortPageLines.Number(unmarked.Total)} new listed form(s) read as multiple values of one feature (e.g. \"{ShortPageLines.Cut(first.Word, 24)}\": {ShortPageLines.Number(first.ReadingCount)} {first.Feature} readings).");
        }
        if (check.Never.Unkept is { Count: > 0 } unkept)
            orderedChanges.Add($"Unkept never-forms (info): {ShortPageLines.Number(unkept.Count)} not in any active negative set.");
        foreach (var line in ShortPageLines.ApprovedMatchLines(check.ApprovedMatches))
            orderedChanges.Add(line);
        if (ShortPageLines.SurfaceEchoLine(check.SurfaceEchoes) is { } echoLine)
            orderedChanges.Add(echoLine);
        if (ShortPageLines.UnsegmentableLine(check.Unsegmentable) is { } unsegLine)
            orderedChanges.Add(unsegLine);

        var notes = new List<string>();
        if (decisions.Count > DecisionsShown)
            notes.Add($"And {ShortPageLines.Number(decisions.Count - DecisionsShown)} more decision(s) in details below.");
        if (check.ComparedWith == "saved-project")
            notes.Add("Compared against the saved project (no Baseline captured).");
        if (usesByWordFormD is null && check.Words > 0)
            notes.Add("How often words are used is not known.");

        var collapsedNote = notes.Count == 0 ? Array.Empty<string>() : new[] { string.Join(" ", notes) };
        var linesTaken = 2 + (orderedChanges.Count > 0 ? 1 : 0) + collapsedNote.Length +
            shownDecisions.Sum(d => 1 + d.Answers.Count);
        var cappedChanges = ShortPageLines.OneScreen(orderedChanges, linesTaken);

        return new CheckPageSummary(heading, shownDecisions, cappedChanges, collapsedNote, FullReportPointer);
    }

    private static long? SumUses(IReadOnlyList<string> words, IReadOnlyDictionary<string, long>? usesByWordFormD, int total)
    {
        if (usesByWordFormD is null || words.Count < total)
            return null;
        var sum = 0L;
        foreach (var word in words)
        {
            var key = word.IsNormalized(NormalizationForm.FormD) ? word : word.Normalize(NormalizationForm.FormD);
            if (!usesByWordFormD.TryGetValue(key, out var uses))
                return null;
            sum += uses;
        }
        return sum;
    }

    private static string FormatTopWord(IEnumerable<string> words, IReadOnlyDictionary<string, long>? usesByWordFormD)
    {
        var list = words.Distinct(StringComparer.Ordinal).ToArray();
        if (list.Length == 0) return string.Empty;
        string best;
        if (usesByWordFormD is null)
        {
            best = list.OrderBy(w => w, StringComparer.Ordinal).First();
            return $" e.g. \"{ShortPageLines.Cut(best, 24)}\"";
        }
        best = list
            .OrderByDescending(w =>
            {
                var key = w.IsNormalized(NormalizationForm.FormD) ? w : w.Normalize(NormalizationForm.FormD);
                return usesByWordFormD.TryGetValue(key, out var uses) ? uses : -1L;
            })
            .ThenBy(w => w, StringComparer.Ordinal)
            .First();
        var bestKey = best.IsNormalized(NormalizationForm.FormD) ? best : best.Normalize(NormalizationForm.FormD);
        var bestUses = usesByWordFormD.TryGetValue(bestKey, out var value) ? (long?)value : null;
        return $" Most used: \"{ShortPageLines.Cut(best, 24)}\" ({ShortPageLines.Used(bestUses)}).";
    }
}
