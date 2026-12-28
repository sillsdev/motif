using System.Globalization;
using System.Text.Json;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Gdr;

namespace SIL.Motif.Commands.Review;

/// <summary>What a Trial's Reading delta is held to: expected-change manifests and caps on doubled words.</summary>
/// <param name="RetiredRows">The lines of an expect-retired manifest, or null to hold nothing against the retired side.</param>
/// <param name="AddedRows">The lines of an expect-added manifest, or null to hold nothing against the added side.</param>
/// <param name="MaxDoubled">The most doubled words allowed, or null for no cap.</param>
/// <param name="MaxDoubledFrac">The most doubled words as a fraction of the measured words that parsed before, 0 to 1, or null for no cap.</param>
/// <param name="GoldDoubledRows">The lines of an expect-gold-doubled file, <c>word</c> TAB <c>reason</c>: gold words allowed to gain an unapproved reading, or null for none.</param>
public sealed record TrialExpectations(IReadOnlyList<string>? RetiredRows = null, IReadOnlyList<string>? AddedRows = null,
    long? MaxDoubled = null, double? MaxDoubledFrac = null, IReadOnlyList<string>? GoldDoubledRows = null)
{
    /// <summary>Whether any manifest, cap or waiver was given.</summary>
    public bool Any => RetiredRows is not null || AddedRows is not null || MaxDoubled is not null || MaxDoubledFrac is not null ||
        GoldDoubledRows is not null;
}

/// <summary>
/// Holds a Reading delta to a <see cref="TrialExpectations"/> with the lane gate's rules, so a Trial that already ran
/// answers the gate without a second measurement.
/// </summary>
internal static class TrialExpectationCheck
{
    /// <summary>The message of a request that cannot be evaluated, or null when it can.</summary>
    internal static string? Invalid(TrialExpectations expectations)
    {
        if (expectations.MaxDoubled is < 0) return "--max-doubled must be zero or more.";
        if (expectations.MaxDoubledFrac is { } fraction && !(fraction is >= 0 and <= 1))
            return "--max-doubled-frac must be between 0 and 1.";
        return CompetingParse.ParseWaivers(expectations.GoldDoubledRows).Error;
    }

    /// <summary>
    /// The gold words waived from the new-competing-parse rule and why: those the Trial was queued with, then those of
    /// <paramref name="expectations"/>, which win a word both name. The error is the message of a line that is not <c>word</c> TAB <c>reason</c>.
    /// </summary>
    internal static (IReadOnlyDictionary<string, string> Waivers, string? Error) Waivers(TrialExpectations expectations,
        IReadOnlyList<string>? queued)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var lines in new[] { queued, expectations.GoldDoubledRows })
        {
            var (waivers, error) = CompetingParse.ParseWaivers(lines);
            if (error is not null) return (all, error);
            foreach (var (word, reason) in waivers) all[word] = reason;
        }
        return (all, null);
    }

    /// <summary>Reads the manifest lines into the Readings each word expects, refusing a line that is not a row.</summary>
    internal static (Dictionary<string, Dictionary<string, long>>? Rows, string? Error) Parse(string kind, IReadOnlyList<string> lines,
        bool keepCase)
    {
        var rows = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        for (var index = 0; index < lines.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(lines[index])) continue;
            if (!ReadingManifestFormat.TryParseRow(lines[index], out var word, out var key, out _))
                return (null, $"The {kind} manifest line {index + 1} is not a row of word, signature and count.");
            if (!keepCase) word = ManifestWriter.ManifestWord(word);
            if (!rows.TryGetValue(word, out var readings)) rows[word] = readings = new Dictionary<string, long>(StringComparer.Ordinal);
            // Equal Readings count once, so a row drafted from copies asks for one.
            if (!readings.TryAdd(key, 1))
                return (null, $"The {kind} manifest repeats a Reading of '{word}' on line {index + 1}.");
        }
        return (rows, null);
    }

    /// <summary>The state of a delta and whether draft manifests could mend it.</summary>
    /// <param name="Result">The delta held to the expectations.</param>
    /// <param name="Draftable">Whether the delta fails only where a reviewed manifest would mend it.</param>
    internal sealed record Held(ReadingExpectationResult Result, bool Draftable);

    /// <summary>What the declared gate holds the delta to: the resolved sets and the losses the Trial declared as intended.</summary>
    /// <param name="Sets">The resolved gold, negative and control sets.</param>
    /// <param name="IntendedLosses">The words the Trial declared as intended losses.</param>
    /// <param name="QueuedGoldDoubled">The expect-gold-doubled lines the Trial was queued with.</param>
    /// <param name="InventoryGap">Why phoneme-inventory rejections leave the declared gate unproved, or null.</param>
    internal sealed record GateContext(IReadOnlyList<ResolvedGateSet> Sets, IReadOnlyCollection<string> IntendedLosses,
        IReadOnlyList<string>? QueuedGoldDoubled = null, string? InventoryGap = null)
    {
        /// <summary>The deltas of each writing system, or null when the forms are one writing system's.</summary>
        public IReadOnlyList<IReadOnlyList<ReadingDeltaForm>>? Sides { get; init; }

        /// <summary>The words some writing system did not finish, whatever another one did with them.</summary>
        public IReadOnlyCollection<string>? Unjudged { get; init; }
    }

    /// <summary>Evaluates the delta; the manifests are already parsed with <see cref="Parse"/>.</summary>
    internal static Held Evaluate(IReadOnlyList<ReadingDeltaForm> forms, ReadingDeltaCounts counts,
        TrialExpectations expectations, Dictionary<string, Dictionary<string, long>>? retiredRows,
        Dictionary<string, Dictionary<string, long>>? addedRows, IReadOnlyDictionary<string, string>? aliases, bool keepCase,
        IReadOnlyList<ReadingCoverageGap> gaps, GateContext gate, string? notCurrent = null,
        IReadOnlyList<string>? trialWordSources = null)
    {
        // A manifest row names a word, so it holds the joined delta; the declared sets judge each writing system.
        var sides = gate.Sides ?? [forms];
        // A known non-word that stopped parsing needs no manifest row, which excuses its own writing system alone.
        var judged = SharedSpelling.Join([.. sides.SelectMany(side => side)
                .Where(form => !form.Classes.Contains(ReadingDeltaClasses.Rejected))])
            .Select(form => (Word: keepCase ? form.Word : ManifestWriter.ManifestWord(form.Word), Form: form))
            .GroupBy(item => item.Word, StringComparer.Ordinal).Select(group => group.First()).ToArray();
        var measured = forms.Select(form => keepCase ? form.Word : ManifestWriter.ManifestWord(form.Word))
            .ToHashSet(StringComparer.Ordinal);
        var mismatches = new List<ReadingExpectationMismatch>();
        long mismatched = 0;
        long notMeasured = 0;
        var uncovered = gaps.ToList();
        foreach (var (kind, rows, pick) in new (string, Dictionary<string, Dictionary<string, long>>?,
                     Func<ReadingDeltaForm, IReadOnlyList<(SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature, long Count)>>)[]
                 {
                     (ReadingExpectationKinds.Retired, retiredRows, form => form.Retired),
                     (ReadingExpectationKinds.Added, addedRows, form => form.Added),
                 })
        {
            if (rows is null) continue;
            notMeasured += rows.Keys.Count(word => !measured.Contains(word));
            if (TrialCoverage.Gap(kind == ReadingExpectationKinds.Retired ? TrialCoverage.RetiredManifestSet : TrialCoverage.AddedManifestSet,
                    rows.Keys, measured, keepCase) is { } manifestGap)
                uncovered.Add(manifestGap);
            foreach (var (word, form) in judged)
            {
                var actual = new Dictionary<string, (long Count, SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature)>(StringComparer.Ordinal);
                foreach (var (signature, count) in pick(form))
                    actual[ReadingManifestFormat.Key(signature, aliases)] = (count, signature);
                rows.TryGetValue(word, out var expected);
                expected ??= [];
                var unexpected = actual.Where(pair => !expected.TryGetValue(pair.Key, out var count) || count != pair.Value.Count)
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                var missing = expected.Where(pair => !actual.TryGetValue(pair.Key, out var found) || found.Count != pair.Value)
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                if (unexpected.Length == 0 && missing.Length == 0) continue;
                mismatched++;
                mismatches.Add(new ReadingExpectationMismatch(kind, word,
                    [.. unexpected.Select(pair => new ReadingDeltaReading(pair.Value.Signature.Id, pair.Value.Count,
                        ReadingManifestFormat.ToElement(pair.Value.Signature)))],
                    [.. missing.Select(pair => new ReadingDeltaReading(pair.Key, pair.Value, KeyElement(pair.Key)))]));
            }
        }

        var doubled = forms.Where(form => form.Classes.Contains(ReadingDeltaClasses.Doubled)).Select(form => form.Word)
            .Order(StringComparer.Ordinal).ToArray();
        var parsedBefore = counts.ParsedBefore;
        var (waived, waiverError) = Waivers(expectations, gate.QueuedGoldDoubled);
        // The fraction counts only doubled words nobody declared.
        var declared = waived.Keys.Select(word => word.Normalize(System.Text.NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
        // A word an approved pattern accepts is excused from the caps; the report still lists it.
        var patterned = forms.Where(form => form.Classes.Contains(ReadingDeltaClasses.Doubled) && form.Pattern is { Accepts: true })
            .Select(form => form.Word).ToHashSet(StringComparer.Ordinal);
        var undeclared = doubled.Count(word => !declared.Contains(word.Normalize(System.Text.NormalizationForm.FormC)) && !patterned.Contains(word));
        var capped = doubled.Count(word => !patterned.Contains(word));
        var parts = new List<string>();
        if (expectations.MaxDoubled is { } cap && capped > cap)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"--max-doubled {cap}"));
        if (expectations.MaxDoubledFrac is { } fraction && undeclared > fraction * parsedBefore)
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"--max-doubled-frac {fraction} x {parsedBefore} = {fraction * parsedBefore:g} (undeclared doubled {undeclared})"));
        var overCap = parts.Count > 0;
        var capReason = overCap ? string.Create(CultureInfo.InvariantCulture, $"doubled {capped}{(patterned.Count > 0 ? $" ({patterned.Count} accepted by approved patterns)" : "")} > cap ") + string.Join(" and ", parts) : null;

        var verdict = TrialGateVerdict.Judge(sides, gate.Sets, gate.IntendedLosses, retiredRows is not null, keepCase,
            waived.Keys.ToArray(), gate.Unjudged);
        string state;
        string? reason;
        if (notCurrent is not null)
            (state, reason) = (ReadingExpectationStates.Unmeasured, notCurrent);
        else if (waiverError is not null)
            (state, reason) = (ReadingExpectationStates.Unmeasured, "The Trial's queued gold-doubled waivers are unreadable: " + waiverError);
        else if (counts.Unmeasured > 0)
        {
            state = ReadingExpectationStates.Unmeasured;
            reason = string.Create(CultureInfo.InvariantCulture,
                $"{counts.Unmeasured} forms were not measured on both sides or have no complete Reading identity, so the delta cannot be held to the expectations.");
        }
        else if (uncovered.Count > 0)
            (state, reason) = (ReadingExpectationStates.Unmeasured, TrialCoverage.Reason(uncovered));
        else if (mismatched > 0)
        {
            state = ReadingExpectationStates.Mismatch;
            reason = string.Create(CultureInfo.InvariantCulture,
                $"{mismatched} words differ from the manifests") + (verdict.Failed ? "; " + TrialGateVerdict.Reason(verdict.Sets) : "") +
                (capReason is null ? "." : "; " + capReason + ".");
        }
        else if (verdict.Failed)
        {
            state = ReadingExpectationStates.GateFailed;
            reason = TrialGateVerdict.Reason(verdict.Sets) + (capReason is null ? "." : "; " + capReason + ".");
        }
        else if (gate.InventoryGap is not null)
            (state, reason) = (ReadingExpectationStates.Unmeasured, gate.InventoryGap);
        else if (overCap)
        {
            state = ReadingExpectationStates.DoubledOverCap;
            reason = capReason;
        }
        else (state, reason) = (ReadingExpectationStates.Green, null);

        var result = new ReadingExpectationResult(state, reason, mismatched,
            [.. mismatches.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Word, StringComparer.Ordinal)],
            notMeasured, doubled.Length, [.. doubled], parsedBefore, expectations.MaxDoubled,
            expectations.MaxDoubledFrac, overCap)
        {
            DoubledDeclared = doubled.Count(word => declared.Contains(word.Normalize(System.Text.NormalizationForm.FormC))),
            DoubledPatterned = patterned.Count,
            Patterns = PatternRows(forms),
            DoubledUndeclared = undeclared,
            TrialWordCount = measured.Count,
            TrialWordSources = trialWordSources ?? [],
            Uncovered = [.. uncovered.OrderBy(gap => gap.Set, StringComparer.Ordinal)],
            Sets = verdict.Sets,
            IntendedLosses = verdict.Losses,
            GoldDoubled = verdict.GoldDoubled,
        };
        var draftable = state is ReadingExpectationStates.Mismatch or ReadingExpectationStates.GateFailed && !overCap && verdict.Draftable;
        return new Held(result, draftable);
    }

    /// <summary>One row per pattern that met a doubled word; null when none did.</summary>
    private static IReadOnlyList<ReadingPatternRow>? PatternRows(IReadOnlyList<ReadingDeltaForm> forms)
    {
        var met = forms.Where(form => form.Classes.Contains(ReadingDeltaClasses.Doubled) && form.Pattern is not null)
            .GroupBy(form => form.Pattern!.PatternId, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).ToArray();
        if (met.Length == 0) return null;
        return [.. met.Select(group =>
        {
            var cover = group.First().Pattern!;
            var accepted = group.Where(form => form.Pattern!.Accepts).ToArray();
            var disapproved = group.Where(form => !form.Pattern!.Accepts).Select(form => form.Word).Order(StringComparer.Ordinal).ToArray();
            var before = forms.LongCount(form => string.Equals(form.PatternBefore, cover.PatternId, StringComparison.Ordinal));
            var added = accepted.LongCount(form => !string.Equals(form.PatternBefore, cover.PatternId, StringComparison.Ordinal));
            return new ReadingPatternRow(cover.PatternId, cover.Name, cover.Section, accepted.Length,
                [.. accepted.Select(form => form.Word).Order(StringComparer.Ordinal).Take(5)], [.. disapproved.Take(5)], disapproved.Length,
                before, added);
        })];
    }

    private static JsonElement KeyElement(string key)
    {
        using var document = JsonDocument.Parse(key);
        return document.RootElement.Clone();
    }
}
