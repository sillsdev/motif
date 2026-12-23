using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The words <c>check</c> was asked about are missing or more than it takes.</summary>
    public const string CheckWordsInvalid = "check.words-invalid";

    /// <summary>The Draft does not apply to a copy of the project.</summary>
    public const string CheckDraftNotApplicable = "check.draft-not-applicable";

    /// <summary>No parser answered.</summary>
    public const string CheckParserUnavailable = "check.parser-unavailable";

    /// <summary>The parser refused the project or gave no usable answer.</summary>
    public const string CheckParserRefused = "check.parser-refused";

    /// <summary>The copy of the project could not be made, opened, saved or read.</summary>
    public const string CheckFailed = "check.failed";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCheck() =>
    [
        Spec(RefusalCodes.CheckWordsInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.CheckDraftNotApplicable, FailureReason.Refused),
        Spec(RefusalCodes.CheckParserUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.CheckParserRefused, FailureReason.Refused),
        Spec(RefusalCodes.CheckFailed, FailureReason.Refused),
    ];
}
