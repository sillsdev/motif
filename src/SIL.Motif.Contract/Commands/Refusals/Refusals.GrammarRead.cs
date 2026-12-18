using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A grammar read request is not valid.</summary>
    public const string GrammarReadInvalidRequest = "grammar-read.invalid-request";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGrammarRead() =>
    [
        Spec(RefusalCodes.GrammarReadInvalidRequest, FailureReason.InvalidArgument),
    ];
}
