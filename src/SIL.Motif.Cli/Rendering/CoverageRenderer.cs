using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

internal static class CoverageRenderer
{
    private const int MechanismsShown = 10;

    public static string Render(CoverageResponse response)
    {
        var text = new StringBuilder();
        var done = response.Done;
        text.AppendLine($"Done: {done.Verdict} (accounted {Describe(done.Accounted)}; correct {Describe(done.Correct)}; stable {Describe(done.Stable)}).");
        var measured = response.Measured;
        text.AppendLine($"Measured at grammar revision {measured.GrammarRevision} from the parse index ({(measured.IndexBuilt ? "built now" : "loaded")} in " +
            $"{measured.IndexSeconds.ToString("N1", CultureInfo.InvariantCulture)} s; {N(measured.WordsInIndex)} word forms, {N(measured.WordsStopped)} stopped, " +
            $"{N(measured.WordsFailed)} failed, {N(measured.TypesNotParsed)} ledger types not in it).{(measured.ReadingTypesSetAside > 0 ? $" Readings unmeasured for {N(measured.ReadingTypesSetAside)} types: no expected Reading matched a parsed one." : "")}");
        if (response.ParseNote is { } note) text.AppendLine(note);
        text.AppendLine($"Ledger pinned at grammar revision {response.Stamp.LedgerRevision}; tokenizer {response.Stamp.TokenizerId}.");
        text.AppendLine();
        text.AppendLine("State           current types   stale types   current tokens   stale tokens");
        foreach (var (name, split) in States(response.ByState))
            text.AppendLine($"{name,-15} {N(split.Current.Types),13}   {N(split.Stale.Types),11}   {N(split.Current.Tokens),14}   {N(split.Stale.Tokens),12}");
        text.AppendLine();
        AppendAmbiguity(text, response.Ambiguity);
        AppendGold(text, response.Gold);
        text.AppendLine();
        var open = response.Open;
        text.AppendLine($"Open: {N(open.Recurring.Types)} recurring types ({N(open.Recurring.Tokens)} tokens), {N(open.Singletons.Types)} singleton types.");
        if (open.ByMechanism.Count > 0)
        {
            text.AppendLine("Open by mechanism:");
            foreach (var (mechanism, count) in open.ByMechanism.OrderByDescending(item => item.Value.Types)
                         .ThenBy(item => item.Key, StringComparer.Ordinal).Take(MechanismsShown))
                text.AppendLine($"  {mechanism}  {N(count.Types)} ({N(count.Current)} current, {N(count.Stale)} stale)");
            if (open.MechanismTotal > MechanismsShown) text.AppendLine($"  and {open.MechanismTotal - MechanismsShown} more; see --json.");
        }
        if (open.Ranked.Count > 0)
        {
            text.AppendLine($"Top recurring Open types ({open.Ranked.Count} of {N(open.RankedTotal)}):");
            foreach (var item in open.Ranked)
                text.AppendLine($"  {item.Word}  {N(item.Weight)}  {item.Mechanism}" + (item.Stale ? "  stale" : ""));
            if (open.NextStep is not null) text.AppendLine(open.NextStep);
        }
        return text.ToString();
    }

    private static void AppendAmbiguity(StringBuilder text, CoverageAmbiguity ambiguity)
    {
        text.AppendLine($"Ambiguity at grammar revision {ambiguity.GrammarRevision}, over {ambiguity.Denominator}:");
        foreach (var (name, count) in new[] { ("all", ambiguity.All), ("expected", ambiguity.Expected), ("unverified", ambiguity.Unverified), ("other states", ambiguity.OtherStates) })
            text.AppendLine($"  {name,-12} {N(count.Ambiguous.Types)} of {N(count.Parsed.Types)} types ({R(count.AmbiguousShare.Types)}), " +
                $"{N(count.Ambiguous.Tokens)} of {N(count.Parsed.Tokens)} running words ({R(count.AmbiguousShare.Tokens)}) have 2 or more Readings; " +
                $"{N(count.ReadingsUnmeasured.Types)} types unmeasured");
    }

    private static void AppendGold(StringBuilder text, CoverageGold gold)
    {
        var set = gold.Set;
        text.AppendLine($"Gold at grammar revision {gold.GrammarRevision}, over {N(set.Total.Types)} {gold.SetDenominator} ({N(set.Total.Tokens)} running words); types / running words:");
        foreach (var (name, count, share) in new[]
                 {
                     ("right", set.Right, set.RightShare), ("partly right", set.PartlyRight, set.PartlyRightShare), ("wrong only", set.WrongOnly, set.WrongOnlyShare),
                     ("not parsed", set.NotParsed, set.NotParsedShare), ("unmeasured", set.Unmeasured, set.UnmeasuredShare),
                 })
            text.AppendLine($"  {name,-12} {N(count.Types)} ({R(share.Types)}) / {N(count.Tokens)} ({R(share.Tokens)})");
        if (gold.Audit?.Occurrences is not { } audit)
        {
            text.AppendLine("Audit sample: not measured (see done.correct reasons).");
            return;
        }
        text.AppendLine($"Audit sample, by occurrences (running words), over {N(audit.Total)}: right {N(audit.Right)} ({R(audit.RightShare)}), " +
            $"partly right {N(audit.PartlyRight)} ({R(audit.PartlyRightShare)}), wrong only {N(audit.WrongOnly)} ({R(audit.WrongOnlyShare)}), " +
            $"miss {N(audit.Miss)} ({R(audit.MissShare)}), unmeasured {N(audit.Unmeasured)} ({R(audit.UnmeasuredShare)}).");
        if (gold.Audit!.Types is { } types)
            text.AppendLine($"Audit sample, by types, over {N(types.Total)}: right {N(types.Right)} ({R(types.RightShare)}), " +
                $"partly right {N(types.PartlyRight)} ({R(types.PartlyRightShare)}), wrong only {N(types.WrongOnly)} ({R(types.WrongOnlyShare)}), " +
                $"miss {N(types.Miss)} ({R(types.MissShare)}), unmeasured {N(types.Unmeasured)} ({R(types.UnmeasuredShare)}).");
        else text.AppendLine($"Audit sample, by types: unavailable ({gold.Audit.TypesUnavailable}).");
    }

    private static string R(double? share) => share is { } value ? value.ToString("0.000", CultureInfo.InvariantCulture) : "n/a";

    private static string Describe(CoverageDoneTest test) =>
        test.Verdict + (test.Reasons.Count == 0 ? "" : " [" + string.Join(", ", test.Reasons) + "]");

    private static IEnumerable<(string Name, CoverageCurrentStale Split)> States(CoverageByState state) =>
    [
        ("expected", state.Expected), ("unverified", state.Unverified), ("disposition", state.Disposition),
        ("open", state.Open), ("lost", state.Lost), ("failed", state.Failed),
    ];

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
