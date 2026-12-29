using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A decisions file could not be read, or is empty or not UTF-8.</summary>
    public const string WordDecisionFileInvalid = "word-decision.file-invalid";
    /// <summary>A decisions file is over 50,000 rows or 20 MB; split it and run each part.</summary>
    public const string WordDecisionFileTooLarge = "word-decision.file-too-large";
    /// <summary>A strict import had a row it could not take, so it staged nothing.</summary>
    public const string WordDecisionRowsRefused = "word-decision.rows-refused";
    /// <summary>The import's report cannot be written where asked, or a file is already there.</summary>
    public const string WordDecisionReportUnwritable = "word-decision.report-unwritable";
    /// <summary>An export was asked to read from something other than the store.</summary>
    public const string WordDecisionSourceUnknown = "word-decision.from-unknown";
    /// <summary>The project has no Motif store, so there are no decisions to export.</summary>
    public const string WordDecisionNoStore = "word-decision.no-store";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWordDecision() =>
    [
        Spec(RefusalCodes.WordDecisionFileInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.WordDecisionFileTooLarge, FailureReason.InvalidArgument),
        Spec(RefusalCodes.WordDecisionRowsRefused, FailureReason.Refused),
        Spec(RefusalCodes.WordDecisionReportUnwritable, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.WordDecisionSourceUnknown, FailureReason.InvalidArgument,
            NextStep.Repeat(("from", NextArg.Literal("store")))),
        // Decisions reach the store when a person or the assistant makes them; only they can do that.
        Spec(RefusalCodes.WordDecisionNoStore, FailureReason.NotFound, NextStep.PersonStep()),
    ];
}
