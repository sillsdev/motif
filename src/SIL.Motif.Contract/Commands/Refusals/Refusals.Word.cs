using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>Reading a word's state was cancelled.</summary>
    public const string WordReadStateCancelled = "word.read-state-cancelled";
    /// <summary>A word read-state request is not valid.</summary>
    public const string WordReadStateInvalid = "word.read-state-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWord() =>
    [
        Spec(RefusalCodes.WordReadStateCancelled, FailureReason.Cancelled),
        Spec(RefusalCodes.WordReadStateInvalid, FailureReason.InvalidArgument),
    ];
}
