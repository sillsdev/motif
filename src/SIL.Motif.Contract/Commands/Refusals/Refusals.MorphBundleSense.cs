using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The target analysis is missing, wrong class, or the morph index is out of range.</summary>
    public const string MorphBundleInvalidTarget = "morph-bundle.invalid-target";

    /// <summary>The specified sense is missing, not a LexSense, or has no owning LexEntry.</summary>
    public const string MorphBundleSenseInvalid = "morph-bundle.sense-invalid";

    /// <summary>The specified sense belongs to a different LexEntry than the morph's form or MSA.</summary>
    public const string MorphBundleSenseWrongEntry = "morph-bundle.sense-wrong-entry";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsMorphBundleSense() =>
    [
        Spec(RefusalCodes.MorphBundleInvalidTarget, FailureReason.InvalidArgument),
        Spec(RefusalCodes.MorphBundleSenseInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.MorphBundleSenseWrongEntry, FailureReason.InvalidArgument),
    ];
}
