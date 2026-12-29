using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The copy's destination file, its store or its writing systems already exist; nothing was written.</summary>
    public const string ProjectCopyDestinationExists = "project.copy-destination-exists";
    /// <summary>The copy's destination is the source project; nothing was written.</summary>
    public const string ProjectCopySameProject = "project.copy-same-project";
    /// <summary>No project tag could be chosen or recorded for the copy, so no copy was kept.</summary>
    public const string ProjectCopyNotRegistered = "project.copy-not-registered";
    /// <summary>A file of the copy could not be written, and what the command had written was removed.</summary>
    public const string ProjectCopyFailed = "project.copy-failed";
    /// <summary>A Source's file is missing from the source project's corpora folder, so the copy would hold an empty Source; nothing was kept.</summary>
    public const string ProjectCopySourceMissing = "project.copy-source-missing";
    /// <summary>The copy's Sources could not be checked for their files, so no copy was kept.</summary>
    public const string ProjectCopySourcesUnreadable = "project.copy-sources-unreadable";
    /// <summary>A Source path outside corpora, or a symbolic link in it, is not carried by a copy, so no copy was kept.</summary>
    public const string ProjectCopyCorporaUnsupported = "project.copy-corpora-unsupported";
    /// <summary>The project's records cannot be cut down safely for publication, so no copy was written.</summary>
    public const string ProjectPublishUnsafe = "project.publish-unsafe";
    public const string ProjectBackupUnreadable = "project.backup-unreadable";
    /// <summary>FieldWorks' backup writer could not finish the <c>.fwbackup</c>, so none was kept.</summary>
    public const string ProjectBackupFailed = "project.backup-failed";
    public const string ProjectBusy = "project.busy";
    public const string ProjectStartupBusy = "project.startup-busy";
    public const string ProjectInUse = "project.in-use";
    public const string ProjectInvalid = "project.invalid";
    public const string ProjectNotFound = "project.not-found";
    public const string ProjectOperationIo = "project.operation-io";
    public const string ProjectStoreIo = "project.store-io";
    /// <summary>Windows refused a store file move or open because another process holds the store, its <c>-wal</c> or its <c>-shm</c> open; nothing was changed.</summary>
    public const string ProjectStoreInUse = "project.store-in-use";
    public const string ProjectTagInvalid = "project.tag-invalid";
    public const string ProjectTagTaken = "project.tag-taken";
    public const string ProjectTagUnavailable = "project.tag-unavailable";
    public const string ProjectUnloadable = "project.unloadable";
    /// <summary>A project-level refusal with no more specific code.</summary>
    public const string ProjectRefused = "project.refused";
    /// <summary>FieldWorks is saving the project, so the command was refused as busy.</summary>
    public const string ProjectSaving = "project.saving";
    /// <summary>The project's saved data could not be read.</summary>
    public const string ProjectUnreadable = "project.unreadable";
    /// <summary>ICU or the language tag data could not start on this computer.</summary>
    public const string ProjectWritingSystemLibrary = "project.writing-system-library";
    /// <summary>The project lacks a writing system the command needs.</summary>
    public const string ProjectWritingSystemMissing = "project.writing-system-missing";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsProject() =>
    [
        Spec(RefusalCodes.ProjectBackupUnreadable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProjectBackupFailed, FailureReason.Refused),
        Spec(RefusalCodes.ProjectCopyDestinationExists, FailureReason.Refused),
        Spec(RefusalCodes.ProjectCopyFailed, FailureReason.Refused),
        Spec(RefusalCodes.ProjectCopySourceMissing, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProjectCopySourcesUnreadable, FailureReason.Refused),
        Spec(RefusalCodes.ProjectCopyCorporaUnsupported, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProjectCopyNotRegistered, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.ProjectCopySameProject, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProjectPublishUnsafe, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.ProjectBusy, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(RefusalCodes.ProjectStartupBusy, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(RefusalCodes.ProjectInUse, FailureReason.Busy,
            NextStep.PersonStep()),
        Spec(RefusalCodes.ProjectInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ProjectNotFound, FailureReason.NotFound,
            NextStep.PersonStep()),
        Spec(RefusalCodes.ProjectOperationIo, FailureReason.Busy),
        Spec(RefusalCodes.ProjectStoreIo, FailureReason.Busy),
        Spec(RefusalCodes.ProjectStoreInUse, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(RefusalCodes.ProjectTagInvalid, FailureReason.InvalidArgument,
            Command("project tag --set", Caller("project"))),
        Spec(RefusalCodes.ProjectTagTaken, FailureReason.Refused,
            Command("project tag --set", Caller("project"))),
        Spec(RefusalCodes.ProjectTagUnavailable, FailureReason.Refused,
            Command("project tag --set", Caller("project"))),
        Spec(RefusalCodes.ProjectUnloadable, FailureReason.Refused),
        Spec(RefusalCodes.ProjectRefused, FailureReason.Refused),
        Spec(RefusalCodes.ProjectSaving, FailureReason.Busy),
        Spec(RefusalCodes.ProjectUnreadable, FailureReason.Refused),
        Spec(RefusalCodes.ProjectWritingSystemLibrary, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.ProjectWritingSystemMissing, FailureReason.Refused,
            NextStep.PersonStep()),
    ];
}
