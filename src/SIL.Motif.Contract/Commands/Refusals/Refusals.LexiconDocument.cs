using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The lexicon document cannot be read from the path given.</summary>
    public const string LexiconDocumentFileUnreadable = "lexicon-document.file-unreadable";
    /// <summary>The lexicon document's <c>schemaVersion</c> is not 2, the only version Motif reads.</summary>
    public const string LexiconDocumentSchemaUnsupported = "lexicon-document.schema-unsupported";
    /// <summary>The lexicon document is not JSON of the schema-2 shape: a field is missing, unknown or the wrong type.</summary>
    public const string LexiconDocumentInvalid = "lexicon-document.invalid";
    /// <summary>The lexicon document has no stem to stage: every entry is already in the project or cannot be mapped.</summary>
    public const string LexiconDocumentNothingToStage = "lexicon-document.nothing-to-stage";

    /// <summary>The project changed between the preview and the stage, so no Draft was made.</summary>
    public const string LexiconDocumentChangedSincePreview = "lexicon-document.changed-since-preview";
    /// <summary>An entry id of the document is already the id of an object of another class in the project.</summary>
    public const string LexiconDocumentGuidTaken = "lexicon-document.guid-taken";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsLexiconDocument() =>
    [
        Spec(RefusalCodes.LexiconDocumentFileUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.LexiconDocumentSchemaUnsupported, FailureReason.InvalidArgument),
        Spec(RefusalCodes.LexiconDocumentInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.LexiconDocumentNothingToStage, FailureReason.Refused),
        Spec(RefusalCodes.LexiconDocumentChangedSincePreview, FailureReason.Refused),
        Spec(RefusalCodes.LexiconDocumentGuidTaken, FailureReason.Refused),
    ];
}
