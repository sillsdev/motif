using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>Word types or tokens by screen outcome.</summary>
/// <param name="MayParse">Words the screen says the grammar may parse.</param>
/// <param name="CannotParse">Words the screen says the grammar cannot parse.</param>
/// <param name="Undecided">Words the screen could not decide, whatever the reason.</param>
public sealed record ScreenCounts(
    [property: JsonRequired] long MayParse,
    [property: JsonRequired] long CannotParse,
    [property: JsonRequired] long Undecided);

/// <summary>The words left undecided for one reason.</summary>
/// <param name="Reason">The reason code: the parse status in the interim backend, or the code a screening parser gave.</param>
/// <param name="Types">The word types undecided for this reason.</param>
/// <param name="Tokens">The tokens of those types in the Texts.</param>
public sealed record ScreenUndecidedReason(
    [property: JsonRequired] string Reason,
    [property: JsonRequired] long Types,
    [property: JsonRequired] long Tokens);

/// <summary>The counts of the word types whose frequency falls in one band.</summary>
/// <param name="Band">The band label: 1, 2-4, 5-19, 20-99 or 100+ tokens in the Texts.</param>
/// <param name="Types">Word types of the band by outcome.</param>
/// <param name="Tokens">Their tokens by outcome.</param>
public sealed record ScreenBand(
    [property: JsonRequired] string Band,
    [property: JsonRequired] ScreenCounts Types,
    [property: JsonRequired] ScreenCounts Tokens);

/// <summary>What names the grammar a screen was run against.</summary>
/// <param name="Kind">How the identity was made: <c>parse-input-digest</c>, the SHA-256 of the project file and its writing-system files.</param>
/// <param name="Digest">The identity itself.</param>
public sealed record ScreenGrammarIdentity(
    [property: JsonRequired] string Kind,
    [property: JsonRequired] string Digest);

/// <summary>
/// A screen of the whole corpus. It says which word types the grammar may parse, which it cannot parse, and which the screen could not
/// decide, by types and by tokens.
/// </summary>
/// <param name="Backend">What produced the screen, such as <c>interim: full parse</c>.</param>
/// <param name="Grammar">The grammar the screen ran against.</param>
/// <param name="CorpusDigest">The digest of the word types and their frequencies the screen covered.</param>
/// <param name="ParserIdentity">The parser build, as the parse index keys it.</param>
/// <param name="BaselineDigest">The semantic digest of the project's current Baseline when the screen ran, or null when there is none.</param>
/// <param name="TakenUtc">When the screen was made, UTC, ISO 8601.</param>
/// <param name="Types">Word types by outcome.</param>
/// <param name="Tokens">Tokens by outcome, from the corpus frequencies.</param>
/// <param name="UndecidedByReason">The undecided words by reason, most types first.</param>
/// <param name="Bands">The same counts by frequency band.</param>
/// <param name="Reused">Whether the parse came from the cache in place of a new run.</param>
/// <param name="Seconds">The seconds the screen took, including a parse when one ran.</param>
/// <param name="Statement">The result in words: may parse X, cannot parse Y, undecided Z.</param>
/// <param name="Notes">Facts the reader needs, such as what the corpus leaves out.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorpusScreenResponse(
    [property: JsonRequired] string Backend,
    [property: JsonRequired] ScreenGrammarIdentity Grammar,
    [property: JsonRequired] string CorpusDigest,
    [property: JsonRequired] string ParserIdentity,
    string? BaselineDigest,
    [property: JsonRequired] string TakenUtc,
    [property: JsonRequired] ScreenCounts Types,
    [property: JsonRequired] ScreenCounts Tokens,
    [property: JsonRequired] IReadOnlyList<ScreenUndecidedReason> UndecidedByReason,
    [property: JsonRequired] IReadOnlyList<ScreenBand> Bands,
    [property: JsonRequired] bool Reused,
    [property: JsonRequired] double Seconds,
    [property: JsonRequired] string Statement,
    [property: JsonRequired] IReadOnlyList<string> Notes);
