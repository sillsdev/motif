using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Commands.Lexicon;

/// <summary>An id and its display label, as PanGloss writes an authored part of speech, feature or class.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AuthoredRef([property: JsonRequired] string Id, [property: JsonRequired] string Label);

/// <summary>One syntactic feature of a class signature. Its value is a tagged <c>symbolic</c> or <c>complex</c> object, checked by <see cref="LexiconDocumentReader"/>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CanonicalFeature([property: JsonRequired] AuthoredRef Feature, [property: JsonRequired] JsonElement Value);

/// <summary>A class of stems: its part of speech, syntactic features and MPR features (inflection classes and exception features).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClassSignature(
    [property: JsonRequired] string Id, AuthoredRef? Pos, [property: JsonRequired] IReadOnlyList<CanonicalFeature> Features,
    [property: JsonRequired] IReadOnlyList<AuthoredRef> Mpr, [property: JsonRequired] string CanonicalEncoding,
    [property: JsonRequired] int EntryCount);

/// <summary>One stem the speller added: its form, gloss and the classes it is stored under.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SuppliedEntry(
    [property: JsonRequired] string Id, [property: JsonRequired] string Stem, [property: JsonRequired] string Gloss,
    [property: JsonRequired] IReadOnlyList<string> Signatures, [property: JsonRequired] string DateCreated,
    [property: JsonRequired] string DateModified, [property: JsonRequired] JsonElement Authority,
    [property: JsonRequired] JsonElement State);

/// <summary>A PanGloss <c>LexiconDocument</c> of schema version 2, the only one Motif reads.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LexiconDocument(
    [property: JsonRequired] int SchemaVersion, [property: JsonRequired] string GrammarName,
    [property: JsonRequired] string SourceGrammarFingerprint, string? GlossLanguage,
    [property: JsonRequired] IReadOnlyList<ClassSignature> Signatures, [property: JsonRequired] IReadOnlyList<SuppliedEntry> Entries);
