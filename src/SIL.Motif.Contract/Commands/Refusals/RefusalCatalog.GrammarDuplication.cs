using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGrammarDuplication() =>
    [
        Spec(RefusalCodes.GrammarDuplicationNoParse, FailureReason.Refused, Command("assess", Caller("project"))),
    ];
}
