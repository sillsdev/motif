using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A Proposal's after state could not be built to trace a word against.</summary>
    public const string WordTraceAfterUnavailable = "wordtrace.after-unavailable";
    public const string WordTraceCancelled = "wordtrace.cancelled";
    public const string WordTraceMalformedDiagnostic = "wordtrace.malformed-diagnostic";
    public const string WordTraceMalformedOutput = "wordtrace.malformed-output";
    public const string WordTraceNoBaseline = "wordtrace.no-baseline";
    public const string WordTraceParserRefused = "wordtrace.parser-refused";
    public const string WordTraceParserUnavailable = "wordtrace.parser-unavailable";
    /// <summary>A saved trace file could not be read.</summary>
    public const string WordTraceDiagnosticUnreadable = "wordtrace.diagnostic-unreadable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWordtrace() =>
    [
        Spec(RefusalCodes.WordTraceAfterUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.WordTraceCancelled, FailureReason.Cancelled),
        Spec(RefusalCodes.WordTraceMalformedDiagnostic, FailureReason.Refused),
        Spec(RefusalCodes.WordTraceMalformedOutput, FailureReason.Refused),
        Spec(RefusalCodes.WordTraceNoBaseline, FailureReason.Refused),
        Spec(RefusalCodes.WordTraceParserRefused, FailureReason.Refused),
        Spec(RefusalCodes.WordTraceParserUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.WordTraceDiagnosticUnreadable, FailureReason.NotFound),
    ];
}
