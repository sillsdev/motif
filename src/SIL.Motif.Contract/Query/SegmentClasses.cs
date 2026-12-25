using System.Globalization;
using System.Text;

namespace SIL.Motif.Contract.Query;

/// <summary>
/// A project's phoneme-inventory classes for vowel/consonant classification and same-class control selection,
/// replacing hardcoded Latin-script assumptions (<c>"aeiou"</c> and Latin consonant groups) whenever an inventory
/// or segment file supplies classes.
/// </summary>
public sealed class SegmentClasses
{
    private const string DefaultLatinVowels = "aeiou";
    private static readonly string[] DefaultLatinGroups = ["pbf", "td", "kgqc", "szxj", "mn", "lr", "wy", "h"];
    private static readonly HashSet<int> IpaVowelRunes = [.. "iyɨʉɯuɪʏʊeøɘɵɤoəɛœɜɞʌɔæɐaɶɑɒɚɝᵻᵿ".EnumerateRunes().Select(r => r.Value)];

    /// <summary>No inventory classes supplied; falls back to Unicode letter checks and default Latin vowel/group rules.</summary>
    public static SegmentClasses Empty { get; } = new([], [], []);

    private readonly HashSet<string> _vowels;
    private readonly HashSet<string> _lowerVowels;
    private readonly HashSet<string> _consonants;
    private readonly HashSet<string> _lowerConsonants;
    private readonly HashSet<string> _groupMembers;
    private readonly List<HashSet<string>> _lowerGroups;
    private readonly IReadOnlyDictionary<char, string[]> _index;

    /// <summary>Creates segment classes from optional vowel, consonant and natural-class segment lists.</summary>
    public SegmentClasses(IEnumerable<string>? vowels = null, IEnumerable<string>? consonants = null,
        IEnumerable<IEnumerable<string>>? groups = null)
    {
        _vowels = Normalize(vowels);
        _lowerVowels = LowerOf(_vowels);
        _consonants = Normalize(consonants);
        _lowerConsonants = LowerOf(_consonants);

        var builtGroups = new List<IReadOnlySet<string>>();
        var builtLower = new List<HashSet<string>>();
        var members = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (groups is not null)
        {
            foreach (var raw in groups)
            {
                var set = Normalize(raw);
                if (set.Count < 2) continue;
                var key = string.Join('\0', set.Order(StringComparer.Ordinal));
                if (!seen.Add(key)) continue;
                builtGroups.Add(set);
                members.UnionWith(set);
            }
        }
        builtGroups.Sort((a, b) => a.Count != b.Count ? a.Count.CompareTo(b.Count)
            : string.CompareOrdinal(string.Join('\0', a.Order(StringComparer.Ordinal)), string.Join('\0', b.Order(StringComparer.Ordinal))));
        foreach (var set in builtGroups) builtLower.Add(LowerOf(set));

        Groups = builtGroups;
        _lowerGroups = builtLower;
        _groupMembers = members;

        var multi = _vowels.Concat(_consonants).Concat(_groupMembers).Where(s => s.Length > 1).ToList();
        _index = multi.Count == 0 ? new Dictionary<char, string[]>() : FormQuery.Index(multi);
    }

    /// <summary>Normalized (NFC) vowel segments declared by the project or segment file.</summary>
    public IReadOnlySet<string> Vowels => _vowels;

    /// <summary>Normalized (NFC) consonant segments declared by the project or segment file.</summary>
    public IReadOnlySet<string> Consonants => _consonants;

    /// <summary>Natural-class segment groups with at least two members, ordered from smallest (most specific) to largest.</summary>
    public IReadOnlyList<IReadOnlySet<string>> Groups { get; }

    /// <summary>True when at least one vowel segment is declared.</summary>
    public bool HasVowels => _vowels.Count > 0;

    /// <summary>True when at least one consonant segment is declared.</summary>
    public bool HasConsonants => _consonants.Count > 0;

    /// <summary>True when any vowel, consonant or natural-class group is declared.</summary>
    public bool HasInventory => _vowels.Count > 0 || _consonants.Count > 0 || Groups.Count > 0;

    /// <summary>
    /// Classifies <paramref name="segment"/> as a vowel using the declared vowel/consonant inventory when available,
    /// otherwise falling back to the default Latin vowel check on the segment's NFD base scalar value.
    /// </summary>
    public bool IsVowel(string segment)
    {
        if (string.IsNullOrEmpty(segment)) return false;
        var nfc = segment.Normalize(NormalizationForm.FormC);
        var lower = nfc.ToLowerInvariant();
        if (HasVowels)
        {
            if (_vowels.Contains(nfc) || _lowerVowels.Contains(lower)) return true;
            if (HasConsonants && (_consonants.Contains(nfc) || _lowerConsonants.Contains(lower))) return false;
            return TryBaseWithoutNonSpacingMarks(nfc, out var baseRune) &&
                _lowerVowels.Contains(Rune.ToLowerInvariant(baseRune).ToString()) &&
                (!HasConsonants || !_lowerConsonants.Contains(Rune.ToLowerInvariant(baseRune).ToString()));
        }
        if (HasConsonants && (_consonants.Contains(nfc) || _lowerConsonants.Contains(lower))) return false;
        var first = Rune.GetRuneAt(nfc.Normalize(NormalizationForm.FormD), 0);
        return Rune.IsLetter(first) && IsDefaultLatinVowel(first);
    }

    /// <summary>
    /// Classifies <paramref name="segment"/> as a consonant: not a vowel, and either declared in <see cref="Consonants"/>
    /// or starting with a Unicode letter scalar value (including non-BMP letters).
    /// </summary>
    public bool IsConsonant(string segment)
    {
        if (string.IsNullOrEmpty(segment) || IsVowel(segment)) return false;
        var nfc = segment.Normalize(NormalizationForm.FormC);
        if (HasConsonants && (_consonants.Contains(nfc) || _lowerConsonants.Contains(nfc.ToLowerInvariant()))) return true;
        return Rune.IsLetter(Rune.GetRuneAt(nfc, 0));
    }

    /// <summary>Maps one segment to <c>"V"</c>, <c>"C"</c>, or the segment itself when it is neither vowel nor consonant.</summary>
    public string Skeleton(string segment) => IsVowel(segment) ? "V" : IsConsonant(segment) ? "C" : segment;

    /// <summary>
    /// Picks up to <paramref name="count"/> same-class control segments from <paramref name="words"/>, preferring peers
    /// from the smallest declared natural class containing <paramref name="gained"/>, then by frequency and ordinal order.
    /// Iterates Unicode scalar values (or multi-character inventory segments) so non-BMP letters are handled properly.
    /// </summary>
    public IReadOnlyList<string> PickControls(string dropped, string gained, int count, IEnumerable<string> words,
        IReadOnlyList<string>? explicitLetters = null)
    {
        if (explicitLetters is { Count: > 0 }) return [.. explicitLetters.Take(count)];
        if (count <= 0) return [];
        var droppedNfc = dropped.Normalize(NormalizationForm.FormC);
        var gainedNfc = gained.Normalize(NormalizationForm.FormC);
        var droppedSingle = SingleSegment(droppedNfc);
        var gainedSingle = SingleSegment(gainedNfc);
        var gainedLower = gainedNfc.ToLowerInvariant();

        var frequency = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            if (string.IsNullOrEmpty(word)) continue;
            if (_index.Count > 0)
            {
                foreach (var token in TextColumns.Tokenize(word.Normalize(NormalizationForm.FormC), _index))
                    if (IsLetterOrKnown(token))
                        frequency[token] = frequency.GetValueOrDefault(token) + 1;
            }
            else
            {
                foreach (var rune in word.Normalize(NormalizationForm.FormC).EnumerateRunes())
                {
                    var text = rune.ToString();
                    if (Rune.IsLetter(rune) || (HasInventory && IsKnown(text)))
                        frequency[text] = frequency.GetValueOrDefault(text) + 1;
                }
            }
        }

        var hasClassRules = HasInventory;
        var vowel = hasClassRules
            ? gainedNfc.Length > 0 && IsVowel(gainedNfc)
            : gainedSingle is not null && IsDefaultLatinVowel(Rune.GetRuneAt(gainedSingle, 0));

        var matchingGroups = new List<HashSet<string>>();
        string? defaultGroup = null;
        if (hasClassRules)
        {
            if (gainedNfc.Length > 0)
            {
                foreach (var group in _lowerGroups)
                    if (group.Contains(gainedLower)) matchingGroups.Add(group);
            }
        }
        else
        {
            defaultGroup = gainedNfc.Length > 0
                ? DefaultLatinGroups.FirstOrDefault(g => g.Contains(gainedNfc, StringComparison.Ordinal))
                : null;
        }

        int GroupRank(string candidate)
        {
            if (hasClassRules)
            {
                var lower = candidate.ToLowerInvariant();
                for (var i = 0; i < matchingGroups.Count; i++)
                    if (matchingGroups[i].Contains(lower)) return i;
                return int.MaxValue;
            }
            return defaultGroup is not null && defaultGroup.Contains(candidate, StringComparison.Ordinal) ? 0 : 1;
        }

        bool SameClass(string candidate) => hasClassRules
            ? IsVowel(candidate) == vowel
            : (IsSingleRune(candidate) && IsDefaultLatinVowel(Rune.GetRuneAt(candidate, 0))) == vowel;

        return [.. frequency.Keys
            .Where(c => c != droppedSingle && c != gainedSingle && SameClass(c))
            .OrderBy(GroupRank)
            .ThenByDescending(c => frequency[c])
            .ThenBy(c => c, StringComparer.Ordinal)
            .Take(count)];
    }

    /// <summary>Trims whitespace, slashes, brackets and leading IPA stress marks from an IPA symbol.</summary>
    public static string CleanIpa(string? ipaSymbol) =>
        string.IsNullOrWhiteSpace(ipaSymbol)
            ? ""
            : ipaSymbol.Trim().TrimStart('/', '[', ']', 'ˈ', 'ˌ', ' ', '\t').TrimEnd('/', '[', ']', ' ', '\t');

    /// <summary>True when an IPA symbol's base scalar value is a canonical IPA vowel symbol.</summary>
    public static bool IsIpaVowel(string? ipaSymbol)
    {
        var cleaned = CleanIpa(ipaSymbol);
        if (cleaned.Length == 0) return false;
        var first = Rune.ToLowerInvariant(Rune.GetRuneAt(cleaned.Normalize(NormalizationForm.FormD), 0));
        return IpaVowelRunes.Contains(first.Value);
    }

    private string? SingleSegment(string nfc)
    {
        if (nfc.Length == 0) return null;
        if (_index.Count > 0)
        {
            var tokens = TextColumns.Tokenize(nfc, _index);
            return tokens.Count == 1 ? tokens[0] : null;
        }
        return IsSingleRune(nfc) ? nfc : null;
    }

    private bool IsLetterOrKnown(string token) =>
        token.Length > 0 && (Rune.IsLetter(Rune.GetRuneAt(token, 0)) || (HasInventory && IsKnown(token)));

    private bool IsKnown(string nfc)
    {
        var lower = nfc.ToLowerInvariant();
        return _vowels.Contains(nfc) || _lowerVowels.Contains(lower) ||
            _consonants.Contains(nfc) || _lowerConsonants.Contains(lower) ||
            _groupMembers.Contains(nfc);
    }

    private static bool IsDefaultLatinVowel(Rune rune)
    {
        var lower = Rune.ToLowerInvariant(rune);
        return lower.IsBmp && DefaultLatinVowels.Contains((char)lower.Value, StringComparison.Ordinal);
    }

    private static bool IsSingleRune(string text)
    {
        if (text.Length == 0) return false;
        var first = Rune.GetRuneAt(text, 0);
        return first.Utf16SequenceLength == text.Length;
    }

    private static bool TryBaseWithoutNonSpacingMarks(string nfc, out Rune baseRune)
    {
        baseRune = default;
        var nfd = nfc.Normalize(NormalizationForm.FormD);
        var count = 0;
        foreach (var rune in nfd.EnumerateRunes())
        {
            if (count == 0)
            {
                if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.NonSpacingMark) return false;
                baseRune = rune;
            }
            else if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.NonSpacingMark)
            {
                return false;
            }
            count++;
        }
        return count > 1;
    }

    private static HashSet<string> Normalize(IEnumerable<string>? segments)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (segments is null) return result;
        foreach (var segment in segments)
            if (!string.IsNullOrEmpty(segment)) result.Add(segment.Normalize(NormalizationForm.FormC));
        return result;
    }

    private static HashSet<string> LowerOf(IEnumerable<string> segments)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in segments) result.Add(segment.ToLowerInvariant());
        return result;
    }
}
