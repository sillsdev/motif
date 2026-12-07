using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsRewriteLexemeForm() =>
    [
        Spec(RefusalCodes.RewriteLexemeFormChooseOne, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormPatternInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormPatternTimeout, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormWhereInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormPatternMatchesNothing, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.RewriteLexemeFormEmptyForm, FailureReason.InvalidArgument, NextStep.Repeat()),
    ];
}
