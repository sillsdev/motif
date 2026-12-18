using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string SelectionDefaultMissing = "selection.default-missing";
    public const string SelectionEmpty = "selection.empty";
    public const string SelectionInvalid = "selection.invalid";
    public const string SelectionNotFound = "selection.not-found";
    public const string SelectionParsimonyNameIsDefault = "selection.parsimony-name-is-default";
    public const string SelectionTextNotFound = "selection.text-not-found";
    /// <summary>A GUID named to be excluded from a Selection is not a Text of the project.</summary>
    public const string SelectionExcludedNotText = "selection.excluded-not-text";
    /// <summary>The default Selection keeps Texts out but no current Baseline (or no Text left) says which words to measure.</summary>
    public const string SelectionExcludedUnresolved = "selection.excluded-unresolved";
    /// <summary>Named words are spelled in a non-default vernacular writing system whose wordform has no default spelling.</summary>
    public const string SelectionWordsUnresolved = "selection.words-unresolved";
    /// <summary>A Selection limit policy is missing or not valid.</summary>
    public const string SelectionInvalidLimits = "selection.invalid-limits";
    /// <summary>The retry source is not a Baseline Coverage Assessment.</summary>
    public const string SelectionRetrySourceInvalid = "selection.retry-source-invalid";
    /// <summary>The retry source Assessment belongs to a different Baseline.</summary>
    public const string SelectionRetrySourceMismatch = "selection.retry-source-mismatch";
    /// <summary>The retry source Assessment is not in the store.</summary>
    public const string SelectionRetrySourceNotFound = "selection.retry-source-not-found";
    /// <summary>The retry source Assessment belongs to a different project.</summary>
    public const string SelectionRetrySourceProjectMismatch = "selection.retry-source-project-mismatch";
    /// <summary>A retry Selection was asked for without a source Assessment id.</summary>
    public const string SelectionRetrySourceRequired = "selection.retry-source-required";
    /// <summary>A source Assessment id was given without a retry kind.</summary>
    public const string SelectionRetrySourceWithoutRetry = "selection.retry-source-without-retry";
    /// <summary>The retry parser-work threshold is invalid.</summary>
    public const string SelectionRetryWorkInvalid = "selection.retry-work-invalid";
    /// <summary>The saved Selection changed since the window last read it.</summary>
    public const string SelectionRevisionConflict = "selection.revision-conflict";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsSelection() =>
    [
        Spec(RefusalCodes.SelectionDefaultMissing, FailureReason.Refused),
        Spec(RefusalCodes.SelectionEmpty, FailureReason.Refused),
        Spec(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.SelectionParsimonyNameIsDefault, FailureReason.Refused),
        Spec(RefusalCodes.SelectionTextNotFound, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionExcludedNotText, FailureReason.InvalidArgument,
            Command("texts list", Caller("project"))),
        Spec(RefusalCodes.SelectionExcludedUnresolved, FailureReason.Refused,
            Command("baseline capture", Caller("project"))),
        Spec(RefusalCodes.SelectionWordsUnresolved, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionInvalidLimits, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetrySourceInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetrySourceMismatch, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetrySourceNotFound, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetrySourceProjectMismatch, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetrySourceRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetrySourceWithoutRetry, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRetryWorkInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.SelectionRevisionConflict, FailureReason.Refused),
    ];
}
