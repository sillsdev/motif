namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Reads a PanGloss lexicon document of added stems and stages one entry creation per stem in a new Draft. Without a Draft
/// name it is a dry run that writes nothing. It never applies; a person does.
/// </summary>
/// <param name="ProjectPath">The FieldWorks project the stems are added to.</param>
/// <param name="FilePath">The lexicon document, a JSON file of <c>schemaVersion</c> 2.</param>
/// <param name="DraftName">The new Draft to stage the entries in, or <see langword="null"/> for a dry run.</param>
/// <param name="Cursor">The nextCursor of a previous response, to list the next page of unmapped stems.</param>
/// <param name="Limit">How many unmapped stems a page lists; the default is 25 and the most is 200.</param>
/// <param name="Autonomous">True when an agent, not a person, is importing.</param>
public sealed record LexiconDocumentImportRequest(string ProjectPath, string FilePath, string? DraftName = null, string? Cursor = null, int? Limit = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)] bool Autonomous = false);
