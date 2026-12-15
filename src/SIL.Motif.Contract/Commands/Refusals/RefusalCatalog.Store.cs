using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsStore() =>
    [
        Spec(RefusalCodes.StoreBackupNoStore, FailureReason.NotFound),
        Spec(RefusalCodes.StorePrunePlanNoStore, FailureReason.Refused),
        Spec(RefusalCodes.StorePrunePlanRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StorePrunePlanStale, FailureReason.Refused),
        Spec(RefusalCodes.StoreBackupDestinationExists, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreBackupDestinationHoldsBackup, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreBackupDestinationIsFile, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreRestoreInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreBackupDestinationOwned, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreRestoreNewerSchema, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRestoreChecksumMismatch, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRestoreOtherProject, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRestorePointMissing, FailureReason.NotFound),
        Spec(RefusalCodes.StoreRestorePointStale, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRestorePointRowsFailed, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRestorePointInvalid, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreInconsistent, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.StoreOtherProject, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreOtherVersion, FailureReason.Refused,
            Command("open", ("path", NextArg.Fact("fwDataPath"))) with { RequiresFact = RefusalFactNames.StoreUpgradable }),
        Spec(RefusalCodes.StoreUpgradeFailed, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRelocateConfirmationRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreRelocateIdentityUnproven, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRelocateNoStore, FailureReason.NotFound),
        Spec(RefusalCodes.StoreUnsupported, FailureReason.Refused),
    ];

    private static IEnumerable<string> WindowCodesStore() =>
    [
        RefusalCodes.StoreInconsistent,
        RefusalCodes.StoreOtherProject,
        RefusalCodes.StoreOtherVersion,
        RefusalCodes.StoreUpgradeFailed,
        RefusalCodes.StoreUnsupported,
    ];
}
