using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>
    /// A <c>store prune</c> Plan only reads: the project store or the machine store is missing, older or unreadable, and a
    /// Plan does not create or upgrade one. Its facts carry <c>store</c> (<c>project</c> or <c>machine</c>) and <c>storePath</c>.
    /// </summary>
    public const string StorePrunePlanNoStore = "store.prune-plan-no-store";
    /// <summary><c>store prune --apply</c> was given no plan id; nothing was removed.</summary>
    public const string StorePrunePlanRequired = "store.prune-plan-required";
    /// <summary>
    /// <c>store prune --apply</c> found that the store no longer yields the plan it was given; nothing was removed. Its facts
    /// carry <c>expectedPlanId</c> and <c>currentPlanId</c>.
    /// </summary>
    public const string StorePrunePlanStale = "store.prune-plan-stale";
    /// <summary>
    /// <c>store prune --forget-missing</c> named a path that is not a Known project with its folder gone; nothing was planned
    /// or removed. Its facts carry <c>path</c>.
    /// </summary>
    public const string StorePruneForgetUnknown = "store.prune-forget-unknown";
    /// <summary><c>store backup</c> found no Motif store beside the project.</summary>
    public const string StoreBackupNoStore = "store.backup-no-store";
    /// <summary><c>store backup</c> was given a destination folder that already holds files; nothing was written.</summary>
    public const string StoreBackupDestinationExists = "store.backup-destination-exists";
    /// <summary><c>store backup</c> was given a destination folder that already holds a finished backup (it has a receipt); nothing was written or replaced.</summary>
    public const string StoreBackupDestinationHoldsBackup = "store.backup-destination-holds-backup";
    /// <summary><c>store backup</c> was given a destination that is an existing file; nothing was written.</summary>
    public const string StoreBackupDestinationIsFile = "store.backup-destination-is-file";
    /// <summary><c>store restore</c> was given a folder with no readable backup receipt, or a receipt that names a file the folder lacks.</summary>
    public const string StoreRestoreInvalid = "store.restore-invalid";
    /// <summary><c>store restore</c> was given a backup whose store schema is newer than this build understands.</summary>
    public const string StoreRestoreNewerSchema = "store.restore-newer-schema";
    /// <summary><c>store restore</c> found a backed-up file whose sha256 differs from its receipt; nothing was changed.</summary>
    public const string StoreRestoreChecksumMismatch = "store.restore-checksum-mismatch";
    /// <summary><c>store restore</c> was given the backup of a different project's store; nothing was changed.</summary>
    public const string StoreRestoreOtherProject = "store.restore-other-project";
    /// <summary><c>store restore-point</c> found no restore point beside the project; Apply writes one each time it changes the project.</summary>
    public const string StoreRestorePointMissing = "store.restore-point-missing";
    /// <summary><c>store restore-point</c> found a restore point that is damaged, was taken at another store schema, or has no store to restore into; nothing was changed.</summary>
    /// <summary><c>store restore-point</c> found the project changed since the Apply the point belongs to; nothing was changed.</summary>
    public const string StoreRestorePointStale = "store.restore-point-stale";
    /// <summary><c>store restore-point</c> would lose issue changes made since the Apply; nothing was changed.</summary>
    public const string StoreRestorePointIssueChanges = "store.restore-point-issue-changes";
    /// <summary><c>store restore-point</c> replaced the project file but could not restore the store rows, so it put the file back.</summary>
    public const string StoreRestorePointRowsFailed = "store.restore-point-rows-failed";
    public const string StoreRestorePointInvalid = "store.restore-point-invalid";
    /// <summary><c>store backup</c> was given a destination inside the store's own files or a folder Motif owns, such as its trial exports; nothing was written.</summary>
    public const string StoreBackupDestinationOwned = "store.backup-destination-owned";
    public const string StoreInconsistent = "store.inconsistent";
    /// <summary>
    /// The project's Motif store was made by another version of Motif. An older one is upgraded on open
    /// (<c>storeUpgradable</c>); a newer one is refused with <c>storeNewer</c>, never reset or deleted: install the
    /// newer Motif or restore a pre-upgrade backup. Its facts carry the store's own path under <c>storePath</c>.
    /// </summary>
    public const string StoreOtherVersion = "store.other-version";
    /// <summary>
    /// Motif could not finish upgrading an older project store: its backup could not be taken, or the upgraded copy could not
    /// be built or moved into place. The store is as it was (or the next open finishes the move) and the backup, when one was
    /// taken, is named. Its facts carry <c>storePath</c>, <c>failedStep</c>, <c>fromSchema</c>, <c>toSchema</c> and, once taken, <c>backupPath</c>.
    /// </summary>
    public const string StoreUpgradeFailed = "store.upgrade-failed";
    /// <summary>
    /// Opening an older project store would delete saved Jobs, Assessments, word results or review reports, and the
    /// caller did not ask for that; nothing was changed. Its facts carry the four counts, <c>fromSchema</c> and <c>toSchema</c>.
    /// </summary>
    public const string StoreUpgradeDeletesResults = "store.upgrade-deletes-results";
    /// <summary>
    /// The Motif store beside the project is registered to a different project, as when a project is copied
    /// or renamed together with its store. Its facts carry <c>storePath</c> and <c>registeredProjectPath</c>.
    /// </summary>
    public const string StoreOtherProject = "store.other-project";
    /// <summary><c>store relocate</c> was run without the confirmation phrase.</summary>
    public const string StoreRelocateConfirmationRequired = "store.relocate-confirmation-required";
    /// <summary><c>store relocate</c> found no project GUID to show the old and new paths hold one project.</summary>
    public const string StoreRelocateIdentityUnproven = "store.relocate-identity-unproven";
    /// <summary><c>store relocate</c> found no Motif store beside the project.</summary>
    public const string StoreRelocateNoStore = "store.relocate-no-store";
    public const string StoreUnsupported = "store.unsupported";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsStore() =>
    [
        Spec(RefusalCodes.StoreBackupNoStore, FailureReason.NotFound),
        Spec(RefusalCodes.StorePrunePlanNoStore, FailureReason.Refused),
        Spec(RefusalCodes.StorePrunePlanRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StorePrunePlanStale, FailureReason.Refused),
        Spec(RefusalCodes.StorePruneForgetUnknown, FailureReason.InvalidArgument),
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
        Spec(RefusalCodes.StoreRestorePointIssueChanges, FailureReason.Refused,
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
        Spec(RefusalCodes.StoreUpgradeDeletesResults, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreUpgradeFailed, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRelocateConfirmationRequired, FailureReason.InvalidArgument),
        Spec(RefusalCodes.StoreRelocateIdentityUnproven, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.StoreRelocateNoStore, FailureReason.NotFound),
        Spec(RefusalCodes.StoreUnsupported, FailureReason.Refused),
    ];
}
