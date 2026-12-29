namespace SIL.Motif.Contract.Responses;

/// <summary>The verified result of preparing a FieldWorks project for Motif human judgments.</summary>
/// <param name="Status"><c>initialized</c> when Motif created the definition, or <c>already-initialized</c> when it reused one.</param>
/// <param name="FieldName">The reserved internal field name.</param>
/// <param name="RecoveryCopyPath">A retained original project copy when cleanup could not be completed.</param>
public sealed record ProjectInitializationResponse(string Status, string FieldName, string? RecoveryCopyPath)
{
    /// <summary><c>HC</c> when this run named it as the parser; null when the project already named one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveParserSet { get; init; }

    /// <summary>The FieldWorks lists this run added; null when the project lacked none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ListsAdded { get; init; }

    /// <summary>That the semantic domains are missing, were added or were kept; null when nothing needs saying.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SemanticDomainsNote { get; init; }

    /// <summary>Why FieldWorks will not parse this project with HermitCrab and how to switch; null when it will.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ParserWarning { get; init; }
}
