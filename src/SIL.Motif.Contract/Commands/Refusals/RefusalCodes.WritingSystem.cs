namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A phoneme has no code in the writing system that would become the default.</summary>
    public const string WsSetDefaultPhonemeNoCode = "ws.set-default.phoneme-no-code";
    /// <summary>Two phonemes or boundary markers share a code, after NFD, in the writing system that would become the default.</summary>
    public const string WsSetDefaultCodeCollision = "ws.set-default.code-collision";
}
