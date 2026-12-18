using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The request names neither one record nor all records of a kind, or both, or an unusable value.</summary>
    public const string RecordExportInvalidRequest = "record-export.invalid-request";
    /// <summary>The project has no such record, or no record kind of that name.</summary>
    public const string RecordExportNotFound = "record-export.not-found";
    /// <summary>The record file cannot be written at the path given, or a file is already there.</summary>
    public const string RecordExportOutputUnwritable = "record-export.output-unwritable";
    /// <summary>A crashed export left set-aside originals (<c>*.bak</c>) beside the targets; nothing is written until a person moves them back or deletes them.</summary>
    public const string RecordExportLeftoverBackup = "record-export.leftover-backup";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsRecordExport() =>
    [
        Spec(RefusalCodes.RecordExportInvalidRequest, FailureReason.InvalidArgument),
        Spec(RefusalCodes.RecordExportNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.RecordExportOutputUnwritable, FailureReason.InvalidArgument),
        Spec(RefusalCodes.RecordExportLeftoverBackup, FailureReason.Refused),
    ];
}
