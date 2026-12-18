using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string ConfigInvalid = "config.invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsConfig() =>
    [
        Spec(RefusalCodes.ConfigInvalid, FailureReason.Refused, NextStep.PersonStep()),
    ];
}
