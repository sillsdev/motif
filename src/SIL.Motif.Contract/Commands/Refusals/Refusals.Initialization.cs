using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The project has no analysis writing system to initialize with.</summary>
    public const string InitializationAnalysisWritingSystemRequired = "initialization.analysis-writing-system-required";
    /// <summary>Initialization was cancelled before the field definition changed.</summary>
    public const string InitializationCancelled = "initialization.cancelled";
    /// <summary>Initialization was asked for without the confirmation phrase.</summary>
    public const string InitializationConfirmationRequired = "initialization.confirmation-required";
    /// <summary>A reserved issue field is defined more than once.</summary>
    public const string InitializationIssueSchemaAmbiguous = "initialization.issue-schema-ambiguous";
    /// <summary>A reserved issue field or the issue record type's id is already used for something else.</summary>
    public const string InitializationIssueSchemaIncompatible = "initialization.issue-schema-incompatible";
    /// <summary>Initialization did not save, so the project is unchanged.</summary>
    public const string InitializationNotSaved = "initialization.not-saved";
    /// <summary>Initialization may or may not have saved; the project needs inspection.</summary>
    public const string InitializationOutcomeUnknown = "initialization.outcome-unknown";
    /// <summary>A private recovery copy could not be made, so the project was not changed.</summary>
    public const string InitializationRecoveryCopyFailed = "initialization.recovery-copy-failed";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsInitialization() =>
    [
        Spec(RefusalCodes.InitializationAnalysisWritingSystemRequired, FailureReason.Refused),
        Spec(RefusalCodes.InitializationCancelled, FailureReason.Cancelled),
        Spec(RefusalCodes.InitializationConfirmationRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.InitializationIssueSchemaAmbiguous, FailureReason.Refused),
        Spec(RefusalCodes.InitializationIssueSchemaIncompatible, FailureReason.Refused),
        Spec(RefusalCodes.InitializationNotSaved, FailureReason.Refused),
        Spec(RefusalCodes.InitializationOutcomeUnknown, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.InitializationRecoveryCopyFailed, FailureReason.Refused),
    ];
}
