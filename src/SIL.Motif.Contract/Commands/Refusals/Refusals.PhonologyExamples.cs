using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string PhonologyExamplesAssessmentNotFound = "phonology-examples.assessment-not-found";
    public const string PhonologyExamplesBaselineChanged = "phonology-examples.baseline-changed";
    public const string PhonologyExamplesEntryNotFound = "phonology-examples.entry-not-found";
    public const string PhonologyExamplesExampleNotFound = "phonology-examples.example-not-found";
    public const string PhonologyExamplesInvalid = "phonology-examples.invalid";
    public const string PhonologyExamplesNoBaseline = "phonology-examples.no-baseline";
    public const string PhonologyExamplesProposalNotFound = "phonology-examples.proposal-not-found";
    public const string PhonologyExamplesRevisionConflict = "phonology-examples.revision-conflict";
    public const string PhonologyExamplesRevisionNotFound = "phonology-examples.revision-not-found";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsPhonologyExamples() =>
    [
        Spec(RefusalCodes.PhonologyExamplesAssessmentNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.PhonologyExamplesBaselineChanged, FailureReason.Refused),
        Spec(RefusalCodes.PhonologyExamplesEntryNotFound, FailureReason.NotFound,
            Command("baseline capture", Caller("project"))),
        Spec(RefusalCodes.PhonologyExamplesExampleNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.PhonologyExamplesInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.PhonologyExamplesNoBaseline, FailureReason.Refused,
            Command("baseline capture", Caller("project"))),
        Spec(RefusalCodes.PhonologyExamplesProposalNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.PhonologyExamplesRevisionConflict, FailureReason.Refused),
        Spec(RefusalCodes.PhonologyExamplesRevisionNotFound, FailureReason.NotFound),
    ];
}
