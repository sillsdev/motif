using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A segment's Notes changed since the Note edit was composed.</summary>
    public const string TextNotesStaleSource = "text-notes.stale-source";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsTextNotes() =>
    [
        Spec(RefusalCodes.TextNotesStaleSource, FailureReason.Refused),
    ];
}
