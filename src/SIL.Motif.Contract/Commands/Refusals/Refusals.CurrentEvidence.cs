using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The exact Baseline file behind the current evidence is missing.</summary>
    public const string CurrentEvidenceBaselineUnavailable = "current-evidence.baseline-unavailable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCurrentEvidence() =>
    [
        Spec(RefusalCodes.CurrentEvidenceBaselineUnavailable, FailureReason.StoreInconsistent),
    ];
}
