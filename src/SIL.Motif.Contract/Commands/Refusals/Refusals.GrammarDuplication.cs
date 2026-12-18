using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>No stored parse of the default Selection matches the current Baseline, so there are no doubled words to count.</summary>
    public const string GrammarDuplicationNoParse = "grammar-duplication.no-parse";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGrammarDuplication() =>
    [
        Spec(RefusalCodes.GrammarDuplicationNoParse, FailureReason.Refused, Command("assess", Caller("project"))),
    ];
}
