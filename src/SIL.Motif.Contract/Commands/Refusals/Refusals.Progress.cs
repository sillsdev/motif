using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The saved Text Progress projection has not been published or needs reconciliation.</summary>
    public const string ProgressIndexNotReady = "progress.index-not-ready";
    /// <summary>A Progress request has an unsupported scope or detail.</summary>
    public const string ProgressInvalidRequest = "progress.invalid-request";
    /// <summary>A Progress page belongs to a revision that has since changed.</summary>
    public const string ProgressRevisionChanged = "progress.revision-changed";
    /// <summary>A requested Text is absent from the saved Progress projection.</summary>
    public const string ProgressTextNotFound = "progress.text-not-found";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsProgress() =>
    [
        Spec(RefusalCodes.ProgressIndexNotReady, FailureReason.Refused),
        Spec(RefusalCodes.ProgressInvalidRequest, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProgressRevisionChanged, FailureReason.Refused),
        Spec(RefusalCodes.ProgressTextNotFound, FailureReason.NotFound),
    ];
}
