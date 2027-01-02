using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Parsing;

/// <summary>Why a word failed segmentation at the reported grapheme span.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UnsegmentableKind>))]
public enum UnsegmentableKind
{
    [JsonStringEnumMemberName("missing-grapheme")] MissingGrapheme,
    [JsonStringEnumMemberName("unmapped-sequence")] UnmappedSequence,
    [JsonStringEnumMemberName("whitespace")] Whitespace,
    [JsonStringEnumMemberName("unknown-position")] UnknownPosition,
}

/// <summary>One observed <c>invalid_shape</c> word on either side of a comparison.</summary>
public sealed record UnsegmentableWord(
    string Word,
    UnsegmentablePosition? Position,
    bool IsBefore,
    bool IsAfter);

/// <summary>Grouped count of <c>invalid_shape</c> words sharing a root cause span.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnsegmentableCause(
    [property: JsonRequired] string Label,
    [property: JsonRequired] UnsegmentableKind Kind,
    [property: JsonRequired] int WordTypes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Uses,
    [property: JsonRequired] IReadOnlyList<string> Examples);

/// <summary>Summary of <c>invalid_shape</c> words before and after a change, grouped by grapheme cause.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnsegmentableAuditSummary(
    [property: JsonRequired] int BeforeWordTypes,
    [property: JsonRequired] int AfterWordTypes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BeforeUses,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? AfterUses,
    [property: JsonRequired] int IntroducedWordTypes,
    [property: JsonRequired] int FixedWordTypes,
    [property: JsonRequired] IReadOnlyList<UnsegmentableCause> Causes)
{
    /// <summary>Maximum number of grouped causes retained.</summary>
    public const int CausesKept = 10;

    /// <summary>Maximum example words retained per cause.</summary>
    public const int ExamplesKept = 3;
}

/// <summary>
/// Groups <c>invalid_shape</c> words using PanGloss's <c>unsegmentableAt</c> scalar-value offset
/// and the grammar's <c>PhCode</c> graphemes, without re-implementing segmentation.
/// </summary>
public static class UnsegmentableAudit
{
    private const int TieBarCodePoint = 0x0361;

    /// <summary>Summarizes unsegmentable observations; returns null when both sides have zero words.</summary>
    public static UnsegmentableAuditSummary? Summarize(
        IReadOnlyCollection<string> phCodeGraphemes,
        IEnumerable<UnsegmentableWord> observations,
        IReadOnlyDictionary<string, long>? usesByWordFormD)
    {
        ArgumentNullException.ThrowIfNull(phCodeGraphemes);
        ArgumentNullException.ThrowIfNull(observations);

        var codeSet = new HashSet<string>(StringComparer.Ordinal);
        var knownRunes = new HashSet<int>();
        foreach (var raw in phCodeGraphemes)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            var nfd = raw.IsNormalized(NormalizationForm.FormD) ? raw : raw.Normalize(NormalizationForm.FormD);
            codeSet.Add(nfd);
            foreach (var rune in nfd.EnumerateRunes())
                knownRunes.Add(rune.Value);
        }

        var beforeTypes = 0;
        var afterTypes = 0;
        var beforeUsesSum = 0L;
        var afterUsesSum = 0L;
        var beforeUsesKnown = usesByWordFormD is not null;
        var afterUsesKnown = usesByWordFormD is not null;
        var introducedTypes = 0;
        var fixedTypes = 0;
        var groups = new Dictionary<(string Label, UnsegmentableKind Kind), CauseBucket>();

        foreach (var obs in observations)
        {
            if (!obs.IsBefore && !obs.IsAfter) continue;
            var key = obs.Word.IsNormalized(NormalizationForm.FormD)
                ? obs.Word : obs.Word.Normalize(NormalizationForm.FormD);
            long? uses = null;
            if (usesByWordFormD is not null && usesByWordFormD.TryGetValue(key, out var found))
                uses = found;

            if (obs.IsBefore)
            {
                beforeTypes++;
                if (uses is { } bu) beforeUsesSum += bu;
                else beforeUsesKnown = false;
            }
            if (obs.IsAfter)
            {
                afterTypes++;
                if (uses is { } au) afterUsesSum += au;
                else afterUsesKnown = false;
            }
            if (obs.IsAfter && !obs.IsBefore) introducedTypes++;
            if (obs.IsBefore && !obs.IsAfter) fixedTypes++;

            // Only group active after-side failures in Causes (fixed-before words are counted in FixedWordTypes only).
            if (!obs.IsAfter)
                continue;
            var (label, kind) = Classify(obs.Word, obs.Position, codeSet, knownRunes);
            var groupKey = (label, kind);
            if (!groups.TryGetValue(groupKey, out var bucket))
                groups[groupKey] = bucket = new CauseBucket(label, kind, usesByWordFormD is not null);
            bucket.Add(obs.Word, uses);
        }

        if (beforeTypes == 0 && afterTypes == 0)
            return null;

        // If every before-side failure was fixed (afterTypes == 0), do not report fixed causes as active after causes.
        var causes = afterTypes == 0
            ? []
            : groups.Values
                .Select(bucket => bucket.Build())
                .OrderByDescending(item => item.Uses ?? -1L)
                .ThenByDescending(item => item.WordTypes)
                .ThenBy(item => item.Label, StringComparer.Ordinal)
                .Take(UnsegmentableAuditSummary.CausesKept)
                .ToArray();

        return new UnsegmentableAuditSummary(
            beforeTypes,
            afterTypes,
            beforeTypes == 0 ? (usesByWordFormD is null ? null : 0L) : beforeUsesKnown ? beforeUsesSum : null,
            afterTypes == 0 ? (usesByWordFormD is null ? null : 0L) : afterUsesKnown ? afterUsesSum : null,
            introducedTypes,
            fixedTypes,
            causes);
    }

    private static (string Label, UnsegmentableKind Kind) Classify(
        string wordAsSent,
        UnsegmentablePosition? at,
        HashSet<string> codeSet,
        HashSet<int> knownRunes)
    {
        if (at is null || at.CharIndex < 0)
            return ("unknown position", UnsegmentableKind.UnknownPosition);

        // Index the word exactly as sent to PanGloss so NFC precomposed characters do not shift charIndex.
        var runes = wordAsSent.EnumerateRunes().ToArray();
        if (at.CharIndex >= runes.Length)
            return ("unknown position", UnsegmentableKind.UnknownPosition);

        var pos = at.CharIndex;
        var start = pos;
        if (pos > 0 && IsModifierOrTie(runes[pos]))
            start = pos - 1;

        var end = pos + 1;
        while (end < runes.Length)
        {
            if (runes[end].Value == TieBarCodePoint)
            {
                end++;
                if (end < runes.Length) end++;
                continue;
            }
            if (IsModifierOrTie(runes[end]))
            {
                end++;
                continue;
            }
            break;
        }

        var spanBuilder = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            var r = runes[i];
            if (Rune.IsWhiteSpace(r))
                return (FormatWhitespace(r), UnsegmentableKind.Whitespace);
            spanBuilder.Append(r.ToString());
        }

        var span = spanBuilder.ToString();
        var spanNfd = span.IsNormalized(NormalizationForm.FormD) ? span : span.Normalize(NormalizationForm.FormD);
        foreach (var rune in spanNfd.EnumerateRunes())
        {
            if (!knownRunes.Contains(rune.Value))
                return (FormatRune(rune), UnsegmentableKind.MissingGrapheme);
        }

        return codeSet.Contains(spanNfd)
            ? (ComposeNfc(span), UnsegmentableKind.UnknownPosition)
            : (ComposeNfc(span), UnsegmentableKind.UnmappedSequence);
    }

    private static bool IsModifierOrTie(Rune rune)
    {
        if (rune.Value == TieBarCodePoint) return true;
        var category = Rune.GetUnicodeCategory(rune);
        return category is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.ModifierLetter;
    }

    private static string FormatWhitespace(Rune rune) => rune.Value switch
    {
        0x0020 => "space (U+0020)",
        0x0009 => "tab (U+0009)",
        0x00A0 => "NBSP (U+00A0)",
        _ => string.Create(CultureInfo.InvariantCulture, $"whitespace (U+{rune.Value:X4})"),
    };

    private static string FormatRune(Rune rune)
    {
        var text = rune.ToString();
        var needsCodePoint = rune.Value > 0x7F || Rune.IsPunctuation(rune) || Rune.IsWhiteSpace(rune) || Rune.IsControl(rune);
        return needsCodePoint
            ? string.Create(CultureInfo.InvariantCulture, $"{text} (U+{rune.Value:X4})")
            : text;
    }

    private static string ComposeNfc(string text) =>
        text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);

    private sealed class CauseBucket(string label, UnsegmentableKind kind, bool trackUses)
    {
        private readonly List<string> _examples = [];
        private int _wordTypes;
        private long _uses;
        private bool _allUsesKnown = trackUses;

        public void Add(string word, long? uses)
        {
            _wordTypes++;
            if (uses is { } value) _uses += value;
            else _allUsesKnown = false;
            if (_examples.Count < UnsegmentableAuditSummary.ExamplesKept)
            {
                var display = ComposeNfc(word);
                if (!_examples.Contains(display, StringComparer.Ordinal))
                    _examples.Add(display);
            }
        }

        public UnsegmentableCause Build() =>
            new(label, kind, _wordTypes, _allUsesKnown ? _uses : null, _examples);
    }
}
