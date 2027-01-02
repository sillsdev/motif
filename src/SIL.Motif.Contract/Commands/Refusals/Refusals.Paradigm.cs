using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A paradigm table request omits a required argument or combines incompatible options.</summary>
    public const string ParadigmInvalidRequest = "paradigm.invalid-request";

    /// <summary>No lexical entry matches the requested lemma identifier or headword.</summary>
    public const string ParadigmLemmaNotFound = "paradigm.lemma-not-found";

    /// <summary>More than one lexical entry shares the requested headword, lexeme form, or citation form; supply a canonical id or GUID instead.</summary>
    public const string ParadigmLemmaAmbiguous = "paradigm.lemma-ambiguous";

    /// <summary>The requested analysis source is not recognized or no matching Assessment exists in the project store.</summary>
    public const string ParadigmAnalysisUnavailable = "paradigm.analysis-unavailable";

    /// <summary>The expected-table file cannot be found or read.</summary>
    public const string ParadigmExpectedUnreadable = "paradigm.expected-unreadable";

    /// <summary>The expected-table file is malformed or holds no valid rows.</summary>
    public const string ParadigmExpectedInvalid = "paradigm.expected-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsParadigm() =>
    [
        Spec(RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ParadigmLemmaNotFound, FailureReason.NotFound,
            Command("query subject", ("from", NextArg.Literal("entries")), Caller("project"))),
        Spec(RefusalCodes.ParadigmLemmaAmbiguous, FailureReason.InvalidArgument,
            Command("query subject", ("from", NextArg.Literal("entries")), Caller("project"))),
        Spec(RefusalCodes.ParadigmAnalysisUnavailable, FailureReason.NotFound),
        Spec(RefusalCodes.ParadigmExpectedUnreadable, FailureReason.NotFound),
        Spec(RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument),
    ];
}
