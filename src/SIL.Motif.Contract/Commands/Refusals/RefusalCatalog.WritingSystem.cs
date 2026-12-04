using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWritingSystem() =>
    [
        Spec(RefusalCodes.WsSetDefaultPhonemeNoCode, FailureReason.Refused,
            Command("compose-retire-phoneme", Caller("project"), ("draft", NextArg.Fact("draftName")))),
        Spec(RefusalCodes.WsSetDefaultCodeCollision, FailureReason.Refused,
            Command("compose-merge-phoneme", Caller("project"), ("draft", NextArg.Fact("draftName")))),
    ];
}
