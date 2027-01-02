namespace SIL.Motif.Contract.Requests;

/// <summary>A request to create a new FieldWorks project with an empty grammar.</summary>
/// <param name="ParentFolder">The existing folder the project's own folder is created in.</param>
/// <param name="Name">The project name; the project lands at <c>{ParentFolder}/{Name}/{Name}.fwdata</c>.</param>
/// <param name="VernacularTag">The BCP 47 tag (or a 3-letter ISO 639-3 code whose BCP 47 equivalent is a 2-letter tag, such as <c>sme</c> for <c>se</c>) of the one vernacular writing system, such as <c>swh</c>. Motif makes no network lookup of it unless <c>MOTIF_SLDR_ONLINE</c> is set, so a valid BCP 47 tag is kept as given except that a local SIL Locale Data Repository cache may standardize it.</param>
/// <param name="VernacularName">The vernacular language's display name, or null for the name the tag already carries.</param>
/// <param name="WordFormingCharacters">
/// Characters, such as an apostrophe, that the vernacular writing system treats as part of a word although
/// Unicode does not class them as letters. Letters and marks need no entry.
/// </param>
/// <param name="AnalysisTag">The BCP 47 tag (or an ISO 639-3 code with a 2-letter BCP 47 equivalent) of the one analysis writing system, or null for <c>en</c>.</param>
/// <param name="VernacularAbbreviation">The vernacular writing system's abbreviation shown beside its tag, or null to use the ISO 639-3 code when resolved from one or LibLCM's default.</param>
public sealed record ProjectCreateRequest(
    string ParentFolder,
    string Name,
    string VernacularTag,
    string? VernacularName = null,
    string? WordFormingCharacters = null,
    string? AnalysisTag = null,
    string? VernacularAbbreviation = null);
