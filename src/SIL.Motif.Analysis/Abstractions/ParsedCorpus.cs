using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Analysis;

/// <summary>Lexical/morphological role of a parsed morpheme, independent of gloss-casing heuristics.</summary>
public enum MorphRole
{
    /// <summary>A root or stem morph.</summary>
    Stem,

    /// <summary>A derivational affix.</summary>
    Derivational,

    /// <summary>An inflectional affix.</summary>
    Inflectional,

    /// <summary>Any other bound affix or clitic.</summary>
    Affix,

    /// <summary>Role is unknown or unannotated.</summary>
    Unknown,
}

/// <summary>Helper predicates for <see cref="MorphRole"/>.</summary>
public static class MorphRoleExtensions
{
    /// <summary>Whether the role represents a bound affix (derivational, inflectional, or unclassified affix).</summary>
    public static bool IsBoundAffix(this MorphRole role) =>
        role is MorphRole.Derivational or MorphRole.Inflectional or MorphRole.Affix;
}

/// <summary>Maps Motif contract morph kind strings (<see cref="MorphKinds"/>) to <see cref="MorphRole"/>.</summary>
public static class MorphRoleMapper
{
    /// <summary>Converts a contract morph kind constant to <see cref="MorphRole"/>; returns <see cref="MorphRole.Unknown"/> when null or unrecognized.</summary>
    public static MorphRole FromMorphKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return MorphRole.Unknown;
        if (string.Equals(kind, MorphKinds.Stem, StringComparison.OrdinalIgnoreCase))
            return MorphRole.Stem;
        if (string.Equals(kind, MorphKinds.Derivational, StringComparison.OrdinalIgnoreCase))
            return MorphRole.Derivational;
        if (string.Equals(kind, MorphKinds.Inflectional, StringComparison.OrdinalIgnoreCase))
            return MorphRole.Inflectional;
        if (string.Equals(kind, MorphKinds.Affix, StringComparison.OrdinalIgnoreCase))
            return MorphRole.Affix;
        return MorphRole.Unknown;
    }
}

/// <summary>Parse status of a corpus word token.</summary>
public enum ParsedWordKind
{
    /// <summary>Unambiguously parsed with a single reading (or an approved reading).</summary>
    Analysed,

    /// <summary>Parsed with multiple competing readings.</summary>
    Ambiguous,

    /// <summary>No reading found by the grammar.</summary>
    Unparsed,

    /// <summary>Non-analysed token (e.g. punctuation or excluded token).</summary>
    Plain,
}

/// <summary>A single morpheme in a parsed reading.</summary>
public interface IParsedMorph
{
    /// <summary>Surface form of the morpheme.</summary>
    string Text { get; }

    /// <summary>Morpheme gloss.</summary>
    string Gloss { get; }

    /// <summary>Morphological role of this morpheme.</summary>
    MorphRole Role { get; }

    /// <summary>Whether this morpheme has zero surface realization.</summary>
    bool IsZero { get; }

    /// <summary>Optional lexicon entry identifier.</summary>
    string? EntryId { get; }

    /// <summary>Optional morphosyntactic analysis identifier.</summary>
    string? MsaId { get; }

    /// <summary>Optional allomorph form identifier.</summary>
    string? AllomorphId { get; }

    /// <summary>Optional grammatical category/POS.</summary>
    string? Category { get; }
}

/// <summary>A single morphological analysis reading of a word.</summary>
public interface IParsedReading
{
    /// <summary>Whether this reading is human-approved.</summary>
    bool Approved { get; }

    /// <summary>Ordered morphemes in surface order.</summary>
    IReadOnlyList<IParsedMorph> Morphs { get; }
}

/// <summary>A word token in a parsed corpus segment.</summary>
public interface IParsedWord
{
    /// <summary>Surface word form.</summary>
    string Surface { get; }

    /// <summary>Parse classification of the word token.</summary>
    ParsedWordKind Kind { get; }

    /// <summary>Optional raw parser state label.</summary>
    string? ParseState { get; }

    /// <summary>Whether the reading list is complete (not capped or timed out).</summary>
    bool Complete { get; }

    /// <summary>Candidate readings produced for this word.</summary>
    IReadOnlyList<IParsedReading> Readings { get; }
}

/// <summary>An aligned segment (sentence, verse, or utterance) of parsed words.</summary>
public interface IParsedSegment
{
    /// <summary>Stable segment identifier used for alignment with target segments.</summary>
    string Id { get; }

    /// <summary>Ordered word tokens in this segment.</summary>
    IReadOnlyList<IParsedWord> Words { get; }
}

/// <summary>A parallel target-language segment aligned by <see cref="Id"/>.</summary>
public sealed record TargetSegment(string Id, IReadOnlyList<string> Tokens);

/// <summary>A candidate root/stem proposed for an unparsed surface word.</summary>
public sealed record StemCandidate(string Stem, string? Category, int AffixCount, double? Score);

/// <summary>Stem-finder candidates returned for a single unparsed word.</summary>
public sealed record WordStemResult(string Word, IReadOnlyList<StemCandidate> Candidates);

/// <summary>Port for discovering plausible unknown stems for unparsed surface forms.</summary>
public interface IStemFinder
{
    /// <summary>Finds candidate stems for a sequence of unparsed words.</summary>
    Task<IReadOnlyDictionary<string, WordStemResult>> FindAsync(
        IEnumerable<string> words,
        int limit = 5,
        CancellationToken ct = default);
}

/// <summary>Default immutable implementation of <see cref="IParsedMorph"/>.</summary>
public sealed record ParsedMorph(
    string Text,
    string Gloss,
    MorphRole Role,
    bool IsZero = false,
    string? EntryId = null,
    string? MsaId = null,
    string? AllomorphId = null,
    string? Category = null) : IParsedMorph;

/// <summary>Default immutable implementation of <see cref="IParsedReading"/>.</summary>
public sealed record ParsedReading(
    IReadOnlyList<IParsedMorph> Morphs,
    bool Approved = false) : IParsedReading;

/// <summary>Default immutable implementation of <see cref="IParsedWord"/>.</summary>
public sealed record ParsedWord(
    string Surface,
    ParsedWordKind Kind,
    IReadOnlyList<IParsedReading> Readings,
    string? ParseState = null,
    bool Complete = true) : IParsedWord;

/// <summary>Default immutable implementation of <see cref="IParsedSegment"/>.</summary>
public sealed record ParsedSegment(
    string Id,
    IReadOnlyList<IParsedWord> Words) : IParsedSegment;

/// <summary>Word surface example paired with its token count.</summary>
public sealed record WordExample(string Word, int Tokens);

/// <summary>Target-language token ranked by 2x2 segment-level log-likelihood ratio.</summary>
public sealed record TargetEquivalent(
    string Token,
    int SharedSegments,
    int ItemSegments,
    int TargetSegments,
    double BaseRate,
    double Llr);
