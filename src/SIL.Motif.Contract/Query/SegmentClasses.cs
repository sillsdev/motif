using System.Globalization;
using System.Text;

namespace SIL.Motif.Contract.Query;

/// <summary>
/// A project's phoneme-inventory classes for vowel/consonant classification, replacing the hardcoded Latin-script
/// assumption (<c>"aeiou"</c>) whenever an inventory or segment file supplies classes.
/// </summary>
public sealed class SegmentClasses
{
    private const string DefaultLatinVowels = "aeiou";
    private static readonly HashSet<int> IpaVowelRunes = [.. "iyɨʉɯuɪʏʊeøɘɵɤoəɛœɜɞʌɔæɐaɶɑɒɚɝᵻᵿ".EnumerateRunes().Select(r => r.Value)];

    /// <summary>No inventory classes supplied; falls back to Unicode letter checks and default Latin vowel/group rules.</summary>
    public static SegmentClasses Empty { get; } = new([], []);

    private readonly HashSet<string> _vowels;
    private readonly HashSet<string> _lowerVowels;
    private readonly HashSet<string> _consonants;
    private readonly HashSet<string> _lowerConsonants;

    /// <summary>Creates segment classes from optional vowel and consonant segment lists.</summary>
    public SegmentClasses(IEnumerable<string>? vowels = null, IEnumerable<string>? consonants = null)
    {
        _vowels = Normalize(vowels);
        _lowerVowels = LowerOf(_vowels);
        _consonants = Normalize(consonants);
        _lowerConsonants = LowerOf(_consonants);

    }

    /// <summary>Normalized (NFC) vowel segments declared by the project or segment file.</summary>
    public IReadOnlySet<string> Vowels => _vowels;

    /// <summary>Normalized (NFC) consonant segments declared by the project or segment file.</summary>
    public IReadOnlySet<string> Consonants => _consonants;

    /// <summary>True when at least one vowel segment is declared.</summary>
    public bool HasVowels => _vowels.Count > 0;

    /// <summary>True when at least one consonant segment is declared.</summary>
    public bool HasConsonants => _consonants.Count > 0;

    /// <summary>True when any vowel or consonant segment is declared.</summary>
    public bool HasInventory => _vowels.Count > 0 || _consonants.Count > 0;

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

    private static bool IsDefaultLatinVowel(Rune rune)
    {
        var lower = Rune.ToLowerInvariant(rune);
        return lower.IsBmp && DefaultLatinVowels.Contains((char)lower.Value, StringComparison.Ordinal);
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
