using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A rich-text field no longer holds the text its edit began from.</summary>
    public const string TextFieldStale = "text.field-stale";

    /// <summary>A paragraph cannot be cleared while a text tag runs across two of its sentences.</summary>
    public const string TextTagBlocksClear = "text.tag-blocks-clear";
    /// <summary>A rich-text edit names a paragraph or character style the project does not have.</summary>
    public const string TextStyleUnknown = "text.style-unknown";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsText() =>
    [
        Spec(RefusalCodes.TextFieldStale, FailureReason.Refused),
        Spec(RefusalCodes.TextTagBlocksClear, FailureReason.Refused),
        Spec(RefusalCodes.TextStyleUnknown, FailureReason.InvalidArgument),
    ];
}
