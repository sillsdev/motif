namespace SIL.Motif.Contract.Responses;

/// <summary>A FieldWorks project with an empty grammar, which Motif created and reopened to verify.</summary>
/// <param name="FwDataPath">The full path of the new <c>.fwdata</c> file.</param>
/// <param name="ProjectName">The project name, which is also its folder and file name.</param>
/// <param name="Vernacular">The vernacular writing system's tag as LibLCM stored it.</param>
/// <param name="VernacularName">The vernacular language's display name.</param>
/// <param name="WordFormingCharacters">The characters declared word-forming beyond letters and marks, in order.</param>
/// <param name="Analysis">The analysis writing system's tag as LibLCM stored it.</param>
/// <param name="SemanticDomainsNote">One line saying the project holds the semantic domain list, and its licence.</param>
public sealed record ProjectCreatedResponse(
    string FwDataPath,
    string ProjectName,
    string Vernacular,
    string VernacularName,
    IReadOnlyList<string> WordFormingCharacters,
    string Analysis,
    string SemanticDomainsNote)
{
    /// <summary>The vernacular writing system's abbreviation as LibLCM stored it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? VernacularAbbreviation { get; init; }

    /// <summary>
    /// Set when <c>--word-forming</c> was omitted and the new project inherited word-forming characters from an
    /// existing stored writing system for the same language tag.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WordFormingNotice { get; init; }
}
