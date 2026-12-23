using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>What the declared gold, negative and control sets make of a Trial's delta, and whether drafts could mend it.</summary>
/// <param name="Sets">One verdict per declared gold, negative or control set.</param>
/// <param name="Losses">The intended losses and what they waived, or null when none was declared.</param>
/// <param name="Draftable">Whether every blocking finding is one a reviewed manifest would mend.</param>
/// <param name="GoldDoubled">The gold words declared as allowed to gain a Reading, with which waived one, or null when none was declared.</param>
internal sealed record TrialGateVerdictResult(IReadOnlyList<ReadingGateSet> Sets, ReadingIntendedLosses? Losses, bool Draftable,
    ReadingIntendedLosses? GoldDoubled = null)
{
    /// <summary>Whether any declared set failed.</summary>
    internal bool Failed => Sets.Any(set => set.State == GateSetStates.Failed);
}

internal static class GateSetStates
{
    internal const string Green = "green";
    internal const string Failed = "failed";
}

/// <summary>
/// Holds each declared gold, negative and control set to the delta with the rules of the lane gate's comparison: a gold word
/// that loses every Reading fails unless the Trial declared it an intended loss; a gold word that changes or loses a Reading
/// fails unless a retired manifest was given to account for it; a negative fails when it newly parses or gains a Reading
/// (one that stops parsing is the intended result); a control fails when any Reading is retired or added.
/// </summary>
internal static class TrialGateVerdict
{
    private const int Listed = 50;

    /// <summary>The id and role of the verdict that holds every measured word to the partial-loss rule.</summary>
    internal const string MeasuredSet = "measured-words";
    internal const string MeasuredRole = "measured";

    /// <summary>Whether no gold word parsed before the Trial, so a green verdict would vouch for nothing.</summary>
    internal static bool Vacuous(IReadOnlyList<ReadingDeltaForm> forms, IEnumerable<ResolvedGateSet> sets, bool keepCase)
    {
        var comparer = TrialCoverage.Comparer(keepCase);
        var parsed = forms.Where(form => form.BeforeCount > 0).Select(form => form.Word.Normalize(NormalizationForm.FormC))
            .ToHashSet(comparer);
        return !sets.Where(set => KindOf(set.Role) == "gold")
            .Any(set => set.Words.Any(word => parsed.Contains(word.Normalize(NormalizationForm.FormC))));
    }

    /// <summary>The kind a declared role judges as, or null for a role that is no part of the gate (tokens, paradigm cells).</summary>
    internal static string? KindOf(string role) => role switch
    {
        _ when CompetingParse.IsGoldRole(role) => "gold",
        "negative" => "negative",
        "control" => "control",
        _ => null,
    };

    internal static TrialGateVerdictResult Judge(IReadOnlyList<ReadingDeltaForm> forms, IEnumerable<ResolvedGateSet> sets,
        IReadOnlyCollection<string> declaredLosses, bool retiredDeclared, bool keepCase,
        IReadOnlyCollection<string>? goldDoubled = null) =>
        Judge([forms], sets, declaredLosses, retiredDeclared, keepCase, goldDoubled, unjudged: null);

    /// <summary>
    /// Holds each writing system's deltas, one list apiece in <c>sides</c>, to the declared sets, so no writing system
    /// answers for another. A word in <c>unjudged</c> was not finished by one of them.
    /// </summary>
    internal static TrialGateVerdictResult Judge(IReadOnlyList<IReadOnlyList<ReadingDeltaForm>> sides,
        IEnumerable<ResolvedGateSet> sets, IReadOnlyCollection<string> declaredLosses, bool retiredDeclared, bool keepCase,
        IReadOnlyCollection<string>? goldDoubled, IReadOnlyCollection<string>? unjudged)
    {
        // Every kind folds case exactly as coverage does, so a word coverage counted as measured is judged here.
        var comparer = TrialCoverage.Comparer(keepCase);
        var byWord = new Dictionary<string, List<(int Side, ReadingDeltaForm Form)>>(comparer);
        for (var side = 0; side < sides.Count; side++)
            foreach (var form in sides[side])
            {
                var key = form.Word.Normalize(NormalizationForm.FormC);
                if (!byWord.TryGetValue(key, out var group)) byWord[key] = group = [];
                group.Add((side, form));
            }
        var unfinished = (unjudged ?? []).Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(comparer);
        var declared = declaredLosses.Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(comparer);
        var waived = new HashSet<string>(comparer);
        // Waivers are exact words, as the publisher and the rig compare them, whatever --keep-case says of the sets.
        var competingFlagged = new HashSet<string>(StringComparer.Ordinal);
        var competingWaived = (goldDoubled ?? []).Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
        var verdicts = new List<ReadingGateSet>();
        var draftable = true;
        var flagged = new HashSet<string>(comparer);
        foreach (var set in sets.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            if (KindOf(set.Role) is not { } kind) continue;
            var found = new Dictionary<string, (bool Blocks, SortedSet<string> Words)>(StringComparer.Ordinal);
            void Add(string name, bool blocks, string word)
            {
                if (!found.TryGetValue(name, out var entry)) found[name] = entry = (blocks, new SortedSet<string>(StringComparer.Ordinal));
                entry.Words.Add(word);
            }
            foreach (var word in set.Words)
            {
                var key = word.Normalize(NormalizationForm.FormC);
                if (!byWord.TryGetValue(key, out var variants))
                {
                    Add("unmeasured", true, word);
                    draftable = false;
                    continue;
                }
                if (unfinished.Contains(key)) { Add("unmeasured", true, word); draftable = false; }
                foreach (var (side, form) in variants)
                {
                    // A never-form one spelling already parsed gains nothing when another spelling starts to.
                    var accepted = variants.Any(other => other.Side == side && other.Form.BeforeCount > 0);
                    var before = form.BeforeCount > 0;
                    var after = form.AfterCount > 0;
                    var changed = form.Classes.Contains(ReadingDeltaClasses.Changed);
                    switch (kind)
                    {
                        case "gold":
                            // Lost whatever the class: a gold word that is also a negative is Rejected, never Lost, once it stops parsing.
                            if (before && !after)
                            {
                                if (declared.Contains(key)) { waived.Add(key); Add("lost-waived", false, word); }
                                else { Add("lost", true, word); draftable = false; }
                            }
                            else if (!retiredDeclared && before && after && changed) { Add("changed", true, word); flagged.Add(key); }
                            else if (!retiredDeclared && before && after && form.Retired.Count > 0) { Add("partial-loss", true, word); flagged.Add(key); }
                            if (form.Classes.Contains(ReadingDeltaClasses.NewCompetingParse))
                            {
                                competingFlagged.Add(key);
                                if (competingWaived.Contains(key)) Add(CompetingParse.Name + "-waived", false, word);
                                else if (form.Pattern is { Accepts: true }) Add(CompetingParse.Name + "-pattern", false, word);
                                else { Add(CompetingParse.Name, true, word); draftable = false; }
                            }
                            break;
                        case "negative":
                            if (form.Classes.Contains(ReadingDeltaClasses.Rejected)) Add("newly-rejected", false, word);
                            else if (!before && after && accepted) Add("already-accepted", false, word);
                            else if (!before && after) { Add("newly-parsing", true, word); draftable = false; }
                            else if (form.Added.Count > 0) { Add("reading-added", true, word); draftable = false; }
                            break;
                        default:
                            if (form.Retired.Count > 0) { Add("reading-retired", true, word); draftable = false; }
                            if (form.Added.Count > 0) { Add("reading-added", true, word); draftable = false; }
                            break;
                    }
                }
            }
            var findings = found.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new ReadingGateFinding(pair.Key, pair.Value.Blocks, pair.Value.Words.Count, [.. pair.Value.Words.Take(Listed)])).ToArray();
            verdicts.Add(new ReadingGateSet(set.Id, set.Role, set.Words.Count,
                findings.Any(item => item.Blocks) ? GateSetStates.Failed : GateSetStates.Green, findings));
        }
        if (!retiredDeclared)
        {
            // The lane gate holds a partial loss against every measured word, not gold alone, until a manifest names it.
            var partial = sides.SelectMany(side => side).Where(form => form.BeforeCount > 0 && form.AfterCount > 0 && form.Retired.Count > 0)
                .Select(form => form.Word).Where(word => !flagged.Contains(word.Normalize(NormalizationForm.FormC))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (partial.Length > 0)
                verdicts.Add(new ReadingGateSet(MeasuredSet, MeasuredRole, partial.Length, GateSetStates.Failed,
                    [new ReadingGateFinding("partial-loss", true, partial.Length, [.. partial.Take(Listed)])]));
        }
        var losses = declaredLosses.Count == 0 ? null : new ReadingIntendedLosses(
            [.. declaredLosses.Select(word => word.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            [.. declaredLosses.Select(word => word.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal)
                .Where(word => waived.Contains(word)).Order(StringComparer.Ordinal)],
            [.. declaredLosses.Select(word => word.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal)
                .Where(word => !waived.Contains(word)).Order(StringComparer.Ordinal)]);
        var doubledDeclared = competingWaived.Order(StringComparer.Ordinal).ToArray();
        var doubled = doubledDeclared.Length == 0 ? null : new ReadingIntendedLosses(doubledDeclared,
            [.. doubledDeclared.Where(competingFlagged.Contains)], [.. doubledDeclared.Where(word => !competingFlagged.Contains(word))]);
        return new TrialGateVerdictResult(verdicts, losses, draftable, doubled);
    }

    /// <summary>Why the gate failed, naming each failed set and finding with its first words.</summary>
    internal static string Reason(IEnumerable<ReadingGateSet> sets)
    {
        var failed = sets.Where(set => set.State == GateSetStates.Failed).ToArray();
        var text = string.Join("; ", failed
            .Select(set => $"{set.Id} ({KindOf(set.Role) ?? set.Role}): " + string.Join(", ", set.Findings.Where(item => item.Blocks)
                .Select(item => $"{item.Kind} {item.Count} [{string.Join(", ", item.Words.Take(5))}{(item.Count > 5 ? ", ..." : "")}]"))));
        if (failed.Any(set => set.Findings.Any(item => item.Blocks && item.Kind == CompetingParse.Name)))
            text += " (a gold word gained an unapproved reading: fix the rule, or declare it with --expect-gold-doubled word<TAB>reason)";
        return failed.Any(set => set.Findings.Any(item => item.Blocks && item.Kind is "partial-loss" or "changed"))
            ? text + " (review them, then pass --expect-retired; --write-manifests drafts it)"
            : text;
    }
}
