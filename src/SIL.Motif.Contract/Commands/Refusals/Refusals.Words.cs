using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The exact Baseline file is missing, so <c>query words +analyses</c> cannot read the stored analyses.</summary>
    public const string WordsBaselineUnavailable = "words.baseline-unavailable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWords() =>
    [
        Spec(RefusalCodes.WordsBaselineUnavailable, FailureReason.StoreInconsistent),
    ];
}
