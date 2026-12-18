using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>Two issue records hold the number the request named, so it names no one issue until a renumber.</summary>
    public const string IssueAmbiguous = "issue.ambiguous";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsIssue() =>
    [
        Spec(RefusalCodes.IssueAmbiguous, FailureReason.Refused),
    ];
}
