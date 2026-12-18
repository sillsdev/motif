using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An uses request names nothing to look up.</summary>
    public const string UsesInvalidRequest = "uses.invalid-request";
    /// <summary>No stored Assessment matches the current Baseline and default Selection.</summary>
    public const string UsesNoAssessment = "uses.no-assessment";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsUses() =>
    [
        Spec(RefusalCodes.UsesInvalidRequest, FailureReason.InvalidArgument),
        Spec(RefusalCodes.UsesNoAssessment, FailureReason.NotFound),
    ];
}
