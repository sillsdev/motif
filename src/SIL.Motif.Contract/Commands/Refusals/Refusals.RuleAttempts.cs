using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string RuleAttemptsInvalid = "rule-attempts.invalid";
    public const string RuleAttemptsNoBaseline = "rule-attempts.no-baseline";
    public const string RuleAttemptsPlanInvalid = "rule-attempts.plan-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsRuleAttempts() =>
    [
        Spec(RefusalCodes.RuleAttemptsInvalid, FailureReason.Refused),
        Spec(RefusalCodes.RuleAttemptsNoBaseline, FailureReason.Refused),
        Spec(RefusalCodes.RuleAttemptsPlanInvalid, FailureReason.Refused),
    ];
}
