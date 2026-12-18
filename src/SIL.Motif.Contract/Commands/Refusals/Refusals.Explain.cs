using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An explain call names no single subject, mixes arguments that belong to different questions, or leaves one out.</summary>
    public const string ExplainRequestInvalid = "explain.request-invalid";
    /// <summary>An explain --expect request names no word, no candidate, or a candidate PanGloss cannot be given, or is over a cap.</summary>
    public const string ExplainExpectInvalid = "explain.expect-invalid";
    /// <summary>An explain --expect choice pins an allomorph with @, which Motif cannot map to the parser's allomorph keys yet.</summary>
    public const string ExplainAllomorphPinUnsupported = "explain.allomorph-pin-unsupported";
    /// <summary>The installed PanGloss does not declare the why-not capability Motif reads, so it cannot answer.</summary>
    public const string ExplainParserUnsupported = "explain.parser-unsupported";
    /// <summary>PanGloss rejected the why-not input, such as an unknown morph id, and said why.</summary>
    public const string ExplainInputRefused = "explain.input-refused";
    /// <summary>PanGloss wrote a why-not report Motif cannot read or that does not match the candidates asked.</summary>
    public const string ExplainMalformed = "explain.malformed";
    /// <summary>The why-not run ended without a complete report, by the wall-clock limit or an unreadable result.</summary>
    public const string ExplainUnfinished = "explain.unfinished";
    /// <summary>A --vs comparison names no word or no Proposal id, or a word or cap Motif cannot trace.</summary>
    public const string ExplainVsInvalid = "explain.vs-invalid";
    /// <summary>The Baseline and Trial traces were made with grammar hashes that do not compare.</summary>
    public const string ExplainIncomparable = "explain.incomparable";

/// <summary>A explain request names no morpheme or word, names both, or is over a cap.</summary>
    public const string ExplainMorphemeInvalid = "explain.morpheme-invalid";
/// <summary>The installed PanGloss does not declare a traced <c>generate</c> serve op, so it cannot generate forms.</summary>
    public const string ExplainFormsParserUnsupported = "explain.forms-parser-unsupported";
/// <summary>A morpheme named in a explain request matches nothing in the project's lexicon.</summary>
    public const string ExplainMorphemeUnresolved = "explain.morpheme-unresolved";
/// <summary>A morpheme named in a explain request matches more than one entry or analysis.</summary>
    public const string ExplainMorphemeAmbiguous = "explain.morpheme-ambiguous";
/// <summary>PanGloss rejected the generate request, such as an unknown entry, and said why.</summary>
    public const string ExplainFormsParserRefused = "explain.forms-parser-refused";
/// <summary>PanGloss wrote a generate answer Motif cannot read.</summary>
    public const string ExplainFormsMalformed = "explain.forms-malformed";
/// <summary>The resident PanGloss failed or timed out before it answered the generate request.</summary>
    public const string ExplainFormsUnfinished = "explain.forms-unfinished";
/// <summary>No analysis of the word could be explained: it has none, or every one has a morph the lexicon cannot name.</summary>
    public const string ExplainNoReading = "explain.no-reading";
    public const string ExplainPathsInvalid = "explain.paths-invalid";
    public const string ExplainPathsUnsupported = "explain.paths-unsupported";
    public const string ExplainPathsCaptureRefused = "explain.paths-capture-refused";
    public const string ExplainPathsMalformed = "explain.paths-malformed";
    public const string ExplainPathsCaptureLimit = "explain.paths-capture-limit";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsExplain() =>
    [
        Spec(RefusalCodes.ExplainRequestInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainExpectInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainAllomorphPinUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainParserUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainInputRefused, FailureReason.Refused),
        Spec(RefusalCodes.ExplainMalformed, FailureReason.Refused),
        Spec(RefusalCodes.ExplainUnfinished, FailureReason.Refused),
        Spec(RefusalCodes.ExplainVsInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainIncomparable, FailureReason.Refused),
        Spec(RefusalCodes.ExplainMorphemeInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainFormsParserUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainMorphemeUnresolved, FailureReason.NotFound),
        Spec(RefusalCodes.ExplainMorphemeAmbiguous, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainFormsParserRefused, FailureReason.Refused),
        Spec(RefusalCodes.ExplainFormsMalformed, FailureReason.Refused),
        Spec(RefusalCodes.ExplainFormsUnfinished, FailureReason.Refused),
        Spec(RefusalCodes.ExplainNoReading, FailureReason.NotFound),
        Spec(RefusalCodes.ExplainPathsInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ExplainPathsUnsupported, FailureReason.Refused),
        Spec(RefusalCodes.ExplainPathsCaptureRefused, FailureReason.Refused),
        Spec(RefusalCodes.ExplainPathsMalformed, FailureReason.Refused),
        Spec(RefusalCodes.ExplainPathsCaptureLimit, FailureReason.Refused),
    ];
}
