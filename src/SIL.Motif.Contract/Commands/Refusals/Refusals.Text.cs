using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A rich-text field no longer holds the text its edit began from.</summary>
    public const string TextFieldStale = "text.field-stale";

    /// <summary>Every sentence of a paragraph cannot go while a tag or chart cell runs across two of them.</summary>
    public const string TextTagBlocksChange = "text.tag-blocks-change";
    /// <summary>A rich-text edit names a paragraph or character style the project does not have.</summary>
    public const string TextStyleUnknown = "text.style-unknown";
    /// <summary>A Genre that Motif did not make already has the name of the Genre "Motif".</summary>
    public const string TextMotifGenreNameTaken = "text.motif-genre-name-taken";
    /// <summary>A Text Motif wrote is no longer in the Genre "Motif".</summary>
    public const string TextMotifGenreMissing = "text.motif-genre-missing";

    /// <summary>Only a Text Motif wrote can be put back into the Genre "Motif".</summary>
    public const string TextNotWrittenByMotif = "text.not-written-by-motif";
    /// <summary>A word to tag is not where the operation says it is in the Text.</summary>
    public const string TextTagTargetMissing = "text.tag-target-missing";
    /// <summary>An id a tag operation needs already names something else.</summary>
    public const string TextTagConflict = "text.tag-conflict";
    public const string TextDeleteMotifWritten = "text.delete-motif-written";
    public const string TextDeleteInSelection = "text.delete-in-selection";
    /// <summary>A paragraph to append is already there with other content.</summary>
    public const string TextParagraphConflict = "text.paragraph-conflict";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsText() =>
    [
        Spec(RefusalCodes.TextFieldStale, FailureReason.Refused),
        Spec(RefusalCodes.TextTagBlocksChange, FailureReason.Refused),
        Spec(RefusalCodes.TextStyleUnknown, FailureReason.InvalidArgument),
        Spec(RefusalCodes.TextMotifGenreNameTaken, FailureReason.Refused),
        Spec(RefusalCodes.TextMotifGenreMissing, FailureReason.Refused),
        Spec(RefusalCodes.TextNotWrittenByMotif, FailureReason.Refused),
        Spec(RefusalCodes.TextTagTargetMissing, FailureReason.Refused),
        Spec(RefusalCodes.TextTagConflict, FailureReason.Refused),
        Spec(RefusalCodes.TextDeleteMotifWritten, FailureReason.Refused),
        Spec(RefusalCodes.TextDeleteInSelection, FailureReason.Refused),
        Spec(RefusalCodes.TextParagraphConflict, FailureReason.Refused),
    ];
}
