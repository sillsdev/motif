using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A phoneme has no code in the writing system that would become the default.</summary>
    public const string WsSetDefaultPhonemeNoCode = "ws.set-default.phoneme-no-code";
    /// <summary>Two phonemes or boundary markers share a code, after NFD, in the writing system that would become the default.</summary>
    public const string WsSetDefaultCodeCollision = "ws.set-default.code-collision";
}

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
