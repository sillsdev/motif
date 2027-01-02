using System.Text;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Diagnostics;

/// <summary>How a sense gloss echoes a surface form.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SurfaceEchoKind>))]
public enum SurfaceEchoKind
{
    [JsonStringEnumMemberName("exact-form")] ExactForm,
    [JsonStringEnumMemberName("form-with-suffix")] FormWithSuffix,
    [JsonStringEnumMemberName("label-with-form")] LabelWithForm,
    [JsonStringEnumMemberName("other-entry-form")] OtherEntryForm,
    [JsonStringEnumMemberName("unrelated-entry-form")] UnrelatedEntryForm,
}

/// <summary>One lexical entry's forms used to detect surface-echo glosses.</summary>
public sealed record LexiconFormFact(
    string EntryId,
    bool IsAffix,
    IReadOnlyList<string> Forms,
    IReadOnlyList<string>? ParsedWordForms = null);

/// <summary>One lexical sense's gloss checked for surface echoes.</summary>
public sealed record SenseGlossFact(string EntryId, string SenseId, bool IsAffix, string Gloss);

/// <summary>One detected surface-echo match for a sense.</summary>
public sealed record SurfaceEchoMatch(
    string EntryId,
    string SenseId,
    bool IsAffix,
    string Gloss,
    string MatchedForm,
    SurfaceEchoKind Kind);

/// <summary>A saved-reading word entry link used to weight echoing senses by running words.</summary>
public sealed record SurfaceEchoReadingUse(
    string Word,
    IReadOnlyList<string> EntryIds,
    long? Uses = null,
    bool IsNewlyRead = false);

/// <summary>One top echoing sense example retained in summaries.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SurfaceEchoExample(
    [property: JsonRequired] string EntryId,
    [property: JsonRequired] string SenseId,
    [property: JsonRequired] string Gloss,
    [property: JsonRequired] string MatchedForm,
    [property: JsonRequired] bool IsAffix,
    [property: JsonRequired] SurfaceEchoKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Uses);

/// <summary>Advisory summary of glosses that repeat a surface form.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SurfaceEchoSummary(
    [property: JsonRequired] int GlossedSenses,
    [property: JsonRequired] int StemEchoSenses,
    [property: JsonRequired] int AffixEchoSenses,
    [property: JsonRequired] int UnrelatedEntrySenses,
    [property: JsonRequired] int ExcludedCapitalizedStems,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? EchoWordTypes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? EchoRunningWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? TotalRunningWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NewlyReadEchoWords,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NewlyReadEchoUses,
    [property: JsonRequired] bool ReadingsAvailable,
    [property: JsonRequired] IReadOnlyList<SurfaceEchoExample> TopExamples)
{
    /// <summary>Maximum number of examples retained in a summary.</summary>
    public const int ExamplesKept = 5;
}

/// <summary>Precomputed lookup index of echoing senses across a lexicon.</summary>
public sealed class SurfaceEchoIndex
{
    internal SurfaceEchoIndex(
        int glossedSenses,
        int stemEchoSenses,
        int affixEchoSenses,
        int unrelatedEntrySenses,
        int excludedCapitalizedStems,
        IReadOnlyDictionary<string, SurfaceEchoMatch> ownEntryMatches,
        IReadOnlyDictionary<string, SurfaceEchoMatch> echoingByEntry,
        IReadOnlyList<SurfaceEchoMatch> unrelatedMatches)
    {
        GlossedSenses = glossedSenses;
        StemEchoSenses = stemEchoSenses;
        AffixEchoSenses = affixEchoSenses;
        UnrelatedEntrySenses = unrelatedEntrySenses;
        ExcludedCapitalizedStems = excludedCapitalizedStems;
        OwnEntryMatches = ownEntryMatches;
        EchoingByEntry = echoingByEntry;
        UnrelatedMatches = unrelatedMatches;
    }

    public int GlossedSenses { get; }
    public int StemEchoSenses { get; }
    public int AffixEchoSenses { get; }
    public int UnrelatedEntrySenses { get; }
    public int ExcludedCapitalizedStems { get; }
    public IReadOnlyDictionary<string, SurfaceEchoMatch> OwnEntryMatches { get; }
    public IReadOnlyDictionary<string, SurfaceEchoMatch> EchoingByEntry { get; }
    public IReadOnlyList<SurfaceEchoMatch> UnrelatedMatches { get; }

    /// <summary>Returns true when the given entry has at least one own-entry echoing sense.</summary>
    public bool IsEchoingEntry(string entryId) => EchoingByEntry.ContainsKey(entryId);
}

/// <summary>Detects sense glosses that repeat a lexical form, excluding Title-Case proper-name stems.</summary>
public static class SurfaceEchoDetector
{
    private static readonly char[] EdgeMarks = [' ', '-', '=', '\t', '\r', '\n'];

    /// <summary>Strips leading and trailing whitespace, hyphens, and equals signs.</summary>
    public static string TrimMarks(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Trim(EdgeMarks);

    /// <summary>Returns true when a raw form carries an affix hyphen or clitic equals marker.</summary>
    public static bool HasAffixMarker(string? rawForm)
    {
        if (string.IsNullOrWhiteSpace(rawForm)) return false;
        var trimmed = rawForm.Trim();
        return trimmed.Length > 0 && (trimmed[0] is '-' or '=' || trimmed[^1] is '-' or '=');
    }

    /// <summary>
    /// Pure per-pair matcher shared by lexicon audits and measure checks.
    /// Flags case-insensitive echoes (<c>form</c>, <c>form.SUFFIX</c>, and for affixes <c>LABEL.form</c>),
    /// excluding Title-Case proper-name stems (starts with uppercase and is not all-caps).
    /// </summary>
    public static SurfaceEchoKind? MatchGlossToForm(
        string gloss,
        string form,
        bool isAffix,
        out bool excludedCapitalizedStem)
    {
        excludedCapitalizedStem = false;
        var trimmedGloss = TrimMarks(gloss);
        var trimmedForm = TrimMarks(form);
        if (trimmedGloss.Length == 0 || trimmedForm.Length == 0)
            return null;

        var normGloss = NormalizeNfd(trimmedGloss);
        var normForm = NormalizeNfd(trimmedForm);

        if (normGloss.Length == normForm.Length &&
            normGloss.Equals(normForm, StringComparison.OrdinalIgnoreCase))
        {
            if (!isAffix && IsTitleCase(normGloss))
            {
                excludedCapitalizedStem = true;
                return null;
            }
            return SurfaceEchoKind.ExactForm;
        }

        if (normGloss.Length > normForm.Length + 1 &&
            normGloss[normForm.Length] == '.' &&
            normGloss.AsSpan(0, normForm.Length).Equals(normForm.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            if (!isAffix && IsTitleCase(normGloss[..normForm.Length]))
            {
                excludedCapitalizedStem = true;
                return null;
            }
            return SurfaceEchoKind.FormWithSuffix;
        }

        if (isAffix && MatchesLabelWithForm(normGloss, normForm))
            return SurfaceEchoKind.LabelWithForm;

        return null;
    }

    /// <summary>
    /// Builds a linear-time lookup index of echoing senses, separating own-entry echoes from
    /// unrelated-entry chance matches and excluding Title-Case proper-name stems.
    /// </summary>
    public static SurfaceEchoIndex BuildIndex(
        IEnumerable<LexiconFormFact> entries,
        IEnumerable<SenseGlossFact> senses)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(senses);

        var entryForms = new Dictionary<string, (bool IsAffix, List<string> Forms, List<string> Parsed)>(StringComparer.Ordinal);
        var formToEntries = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.EntryId)) continue;
            var forms = new List<string>(entry.Forms.Count);
            foreach (var raw in entry.Forms)
            {
                var trimmed = TrimMarks(raw);
                if (trimmed.Length == 0) continue;
                var nfd = NormalizeNfd(trimmed);
                forms.Add(nfd);
                AddFormOwner(formToEntries, nfd.ToLowerInvariant(), entry.EntryId);
            }
            var parsed = new List<string>(entry.ParsedWordForms?.Count ?? 0);
            if (entry.ParsedWordForms is not null)
            {
                foreach (var raw in entry.ParsedWordForms)
                {
                    var trimmed = TrimMarks(raw);
                    if (trimmed.Length == 0) continue;
                    parsed.Add(NormalizeNfd(trimmed));
                }
            }
            entryForms[entry.EntryId] = (entry.IsAffix, forms, parsed);
        }

        var seenGlossed = new HashSet<string>(StringComparer.Ordinal);
        var excludedSenses = new HashSet<string>(StringComparer.Ordinal);
        var ownMatches = new Dictionary<string, SurfaceEchoMatch>(StringComparer.Ordinal);
        var unrelatedMatches = new Dictionary<string, SurfaceEchoMatch>(StringComparer.Ordinal);

        foreach (var sense in senses)
        {
            var gloss = TrimMarks(sense.Gloss);
            if (gloss.Length == 0) continue;
            seenGlossed.Add(sense.SenseId);

            entryForms.TryGetValue(sense.EntryId, out var owner);
            var isAffix = sense.IsAffix || owner.IsAffix;
            var normGloss = NormalizeNfd(gloss);

            SurfaceEchoMatch? best = null;
            var sawTitleCaseExclusion = false;

            if (owner.Forms is not null)
            {
                foreach (var form in owner.Forms)
                {
                    var kind = MatchGlossToForm(normGloss, form, isAffix, out var excluded);
                    if (excluded) sawTitleCaseExclusion = true;
                    if (kind is { } matched)
                    {
                        var candidate = new SurfaceEchoMatch(sense.EntryId, sense.SenseId, isAffix,
                            ComposeNfc(gloss), ComposeNfc(form), matched);
                        if (best is null || CompareMatch(candidate, best) < 0)
                            best = candidate;
                    }
                }
            }

            if (!isAffix && owner.Parsed is not null)
            {
                foreach (var parsedWord in owner.Parsed)
                {
                    var kind = MatchGlossToForm(normGloss, parsedWord, isAffix, out var excluded);
                    if (excluded) sawTitleCaseExclusion = true;
                    if (kind is not null)
                    {
                        var candidate = new SurfaceEchoMatch(sense.EntryId, sense.SenseId, isAffix,
                            ComposeNfc(gloss), ComposeNfc(parsedWord), SurfaceEchoKind.OtherEntryForm);
                        if (best is null || CompareMatch(candidate, best) < 0)
                            best = candidate;
                    }
                }
            }

            if (best is not null)
            {
                if (!ownMatches.TryGetValue(sense.SenseId, out var existing) || CompareMatch(best, existing) < 0)
                    ownMatches[sense.SenseId] = best;
                excludedSenses.Remove(sense.SenseId);
                unrelatedMatches.Remove(sense.SenseId);
                continue;
            }

            if (sawTitleCaseExclusion)
            {
                excludedSenses.Add(sense.SenseId);
                continue;
            }

            if (!isAffix && IsTitleCase(normGloss))
            {
                if (formToEntries.ContainsKey(normGloss.ToLowerInvariant()))
                    excludedSenses.Add(sense.SenseId);
                continue;
            }

            var lookupKey = normGloss.ToLowerInvariant();
            if (formToEntries.TryGetValue(lookupKey, out var owners) && HasOtherEntry(owners, sense.EntryId))
            {
                if (!ownMatches.ContainsKey(sense.SenseId) && !unrelatedMatches.ContainsKey(sense.SenseId))
                {
                    unrelatedMatches[sense.SenseId] = new SurfaceEchoMatch(
                        sense.EntryId, sense.SenseId, isAffix, ComposeNfc(gloss), ComposeNfc(normGloss),
                        SurfaceEchoKind.UnrelatedEntryForm);
                }
            }
        }

        excludedSenses.ExceptWith(ownMatches.Keys);

        var stemCount = 0;
        var affixCount = 0;
        var byEntry = new Dictionary<string, SurfaceEchoMatch>(StringComparer.Ordinal);
        foreach (var match in ownMatches.Values
            .OrderBy(item => item.EntryId, StringComparer.Ordinal)
            .ThenBy(item => item.SenseId, StringComparer.Ordinal))
        {
            if (match.IsAffix) affixCount++;
            else stemCount++;
            byEntry.TryAdd(match.EntryId, match);
        }

        return new SurfaceEchoIndex(
            seenGlossed.Count,
            stemCount,
            affixCount,
            unrelatedMatches.Count,
            excludedSenses.Count,
            ownMatches,
            byEntry,
            unrelatedMatches.Values
                .OrderBy(item => item.EntryId, StringComparer.Ordinal)
                .ThenBy(item => item.SenseId, StringComparer.Ordinal)
                .ToArray());
    }

    /// <summary>Summarizes echoing senses weighted by saved readings and optional running-word counts.</summary>
    public static SurfaceEchoSummary Summarize(
        SurfaceEchoIndex index,
        IEnumerable<SurfaceEchoReadingUse>? readings,
        long? totalRunningWords,
        bool readingsAvailable,
        long? newlyReadEchoWords = null,
        long? newlyReadEchoUses = null,
        bool newlyReadOnly = false)
    {
        ArgumentNullException.ThrowIfNull(index);

        long? echoWordTypes = null;
        long? echoRunningWords = null;
        var entryUses = new Dictionary<string, long>(StringComparer.Ordinal);
        var entryUsesKnown = true;

        if (readingsAvailable && readings is not null)
        {
            var words = 0L;
            var usesSum = 0L;
            var allUsesKnown = true;
            var seenAnyWord = false;
            var countedNewlyReadWords = 0L;
            var countedNewlyReadUses = 0L;
            var allNewUsesKnown = true;

            foreach (var reading in readings)
            {
                seenAnyWord = true;
                SurfaceEchoMatch? matched = null;
                foreach (var entryId in reading.EntryIds)
                {
                    if (index.EchoingByEntry.TryGetValue(entryId, out var candidate))
                    {
                        matched = candidate;
                        break;
                    }
                }
                if (matched is null) continue;

                words++;
                if (reading.Uses is { } count)
                {
                    usesSum += count;
                    entryUses[matched.EntryId] = entryUses.TryGetValue(matched.EntryId, out var prior)
                        ? prior + count : count;
                }
                else
                {
                    allUsesKnown = false;
                    entryUsesKnown = false;
                }

                if (reading.IsNewlyRead)
                {
                    countedNewlyReadWords++;
                    if (reading.Uses is { } newCount) countedNewlyReadUses += newCount;
                    else allNewUsesKnown = false;
                }
            }

            if (newlyReadOnly)
            {
                echoWordTypes = null;
                echoRunningWords = null;
            }
            else
            {
                echoWordTypes = words;
                if (!seenAnyWord)
                    echoRunningWords = totalRunningWords is null ? null : 0L;
                else
                    echoRunningWords = allUsesKnown && (totalRunningWords is not null || words == 0) ? usesSum : null;
            }

            if (newlyReadEchoWords is null)
            {
                newlyReadEchoWords = countedNewlyReadWords;
                newlyReadEchoUses = countedNewlyReadWords == 0 ? 0L : allNewUsesKnown ? countedNewlyReadUses : null;
            }
        }

        var examples = index.OwnEntryMatches.Values
            .Select(match =>
            {
                long? uses = readingsAvailable && entryUsesKnown && entryUses.TryGetValue(match.EntryId, out var value)
                    ? value : null;
                return new SurfaceEchoExample(match.EntryId, match.SenseId, match.Gloss, match.MatchedForm,
                    match.IsAffix, match.Kind, uses);
            })
            .OrderByDescending(item => item.Uses ?? -1L)
            .ThenBy(item => item.Kind)
            .ThenBy(item => item.MatchedForm, StringComparer.Ordinal)
            .ThenBy(item => item.SenseId, StringComparer.Ordinal)
            .Take(SurfaceEchoSummary.ExamplesKept)
            .ToArray();

        return new SurfaceEchoSummary(
            index.GlossedSenses,
            index.StemEchoSenses,
            index.AffixEchoSenses,
            index.UnrelatedEntrySenses,
            index.ExcludedCapitalizedStems,
            echoWordTypes,
            echoRunningWords,
            readingsAvailable ? totalRunningWords : null,
            newlyReadEchoWords,
            newlyReadEchoUses,
            readingsAvailable,
            examples);
    }

    private static void AddFormOwner(Dictionary<string, object> map, string key, string entryId)
    {
        if (!map.TryGetValue(key, out var existing))
        {
            map[key] = entryId;
            return;
        }
        if (existing is string single)
        {
            if (single == entryId) return;
            map[key] = new HashSet<string>(StringComparer.Ordinal) { single, entryId };
            return;
        }
        ((HashSet<string>)existing).Add(entryId);
    }

    private static bool HasOtherEntry(object owners, string entryId) => owners switch
    {
        string single => single != entryId,
        HashSet<string> set => set.Count > 1 || (set.Count == 1 && !set.Contains(entryId)),
        _ => false,
    };

    private static int CompareMatch(SurfaceEchoMatch left, SurfaceEchoMatch right)
    {
        var byKind = KindRank(left.Kind).CompareTo(KindRank(right.Kind));
        if (byKind != 0) return byKind;
        var byForm = string.CompareOrdinal(left.MatchedForm, right.MatchedForm);
        if (byForm != 0) return byForm;
        return string.CompareOrdinal(left.Gloss, right.Gloss);
    }

    private static int KindRank(SurfaceEchoKind kind) => kind switch
    {
        SurfaceEchoKind.ExactForm => 0,
        SurfaceEchoKind.LabelWithForm => 1,
        SurfaceEchoKind.FormWithSuffix => 2,
        SurfaceEchoKind.OtherEntryForm => 3,
        _ => 4,
    };

    private static bool MatchesLabelWithForm(string gloss, string form)
    {
        var lastDot = gloss.LastIndexOf('.');
        if (lastDot <= 0 || lastDot == gloss.Length - 1)
            return false;

        var tail = gloss.AsSpan(lastDot + 1);
        if (!tail.Equals(form.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return false;

        var prefix = gloss.AsSpan(0, lastDot);
        while (prefix.Length > 0)
        {
            var dot = prefix.IndexOf('.');
            var segment = dot < 0 ? prefix : prefix[..dot];
            if (!IsUppercaseTagSegment(segment))
                return false;
            prefix = dot < 0 ? [] : prefix[(dot + 1)..];
        }
        return true;
    }

    private static bool IsUppercaseTagSegment(ReadOnlySpan<char> segment)
    {
        if (segment.Length == 0 || !char.IsAsciiLetterUpper(segment[0]))
            return false;
        for (var i = 1; i < segment.Length; i++)
        {
            var ch = segment[i];
            if (!char.IsAsciiLetterUpper(ch) && !char.IsAsciiDigit(ch) && ch is not ('+' or '/' or '_' or '-'))
                return false;
        }
        return true;
    }

    private static bool IsTitleCase(string text)
    {
        if (text.Length == 0) return false;
        if (!Rune.DecodeFromUtf16(text, out var first, out _).Equals(System.Buffers.OperationStatus.Done))
            return false;
        if (!Rune.IsUpper(first))
            return false;
        return !text.Equals(text.ToUpperInvariant(), StringComparison.Ordinal);
    }

    private static string NormalizeNfd(string text) =>
        text.IsNormalized(NormalizationForm.FormD) ? text : text.Normalize(NormalizationForm.FormD);

    private static string ComposeNfc(string text) =>
        text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
}
