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
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsText() =>
    [
        Spec(RefusalCodes.TextFieldStale, FailureReason.Refused),
        Spec(RefusalCodes.TextTagBlocksChange, FailureReason.Refused),
        Spec(RefusalCodes.TextStyleUnknown, FailureReason.InvalidArgument),
    ];
}
