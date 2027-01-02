using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string ConfigInvalid = "config.invalid";
    public const string ConfigWordSetInvalid = "config.word-set-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsConfig() =>
    [
        Spec(RefusalCodes.ConfigInvalid, FailureReason.Refused, NextStep.PersonStep()),
        Spec(RefusalCodes.ConfigWordSetInvalid, FailureReason.InvalidArgument, NextStep.PersonStep()),
    ];
}
