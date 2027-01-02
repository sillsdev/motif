using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A stored Assessment was asked for by an id that holds no word results in this project.</summary>
    public const string AssessAssessmentNotFound = "assess.assessment-not-found";
    public const string AssessBaselineChanged = "assess.baseline-changed";
    public const string AssessCollectEmpty = "assess.collect-empty";
    public const string AssessInvalidLimit = "assess.invalid-limit";
    public const string AssessInvocationInconsistent = "assess.invocation-inconsistent";
    public const string AssessMeasurementsIncomplete = "assess.measurements-incomplete";
    /// <summary>Motif or the parser exhausted memory while assessing, including a parser memory-ceiling stop.</summary>
    public const string AssessOutOfMemory = "assess.out-of-memory";
    public const string AssessParserKilled = "assess.parser-killed";
    public const string AssessParserMemoryLimit = "assess.parser-memory-limit";
    /// <summary>The caller's bounded wait for the machine-wide PanGloss parser slots ran out; the message names the holder.</summary>
    public const string PanGlossSlotsBusy = "pangloss.slots-busy";
    public const string AssessParserUnavailable = "assess.parser-unavailable";
    /// <summary>The Assessment could not provide usable evidence.</summary>
    public const string AssessUnavailable = "assess.unavailable";
    public const string AssessUnsupportedKind = "assess.unsupported-kind";
    public const string AssessWordsAmbiguous = "assess.words-ambiguous";
    public const string AssessWordsFileEmpty = "assess.words-file-empty";
    public const string AssessWordsMultiWord = "assess.words-multi-word";
    public const string AssessWordsFileNotText = "assess.words-file-not-text";
    public const string AssessWordsFileTooLarge = "assess.words-file-too-large";
    public const string AssessWordsFileBadRow = "assess.words-file-bad-row";
    public const string AssessWordsFileUnreadable = "assess.words-file-unreadable";
    /// <summary>A replacement Assessment was asked for without a complete Assessment of this Baseline to replace.</summary>
    public const string AssessInvalidReplacement = "assess.invalid-replacement";
    /// <summary>An option that reads or writes the Motif store was combined with <c>--no-store</c>.</summary>
    public const string AssessNoStoreIncompatible = "assess.no-store-incompatible";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsAssess() =>
    [
        Spec(RefusalCodes.AssessAssessmentNotFound, FailureReason.NotFound,
            Command("overview", Caller("project"))),
        Spec(RefusalCodes.AssessBaselineChanged, FailureReason.Refused,
            Command("assess", Caller("project"))),
        Spec(RefusalCodes.AssessCollectEmpty, FailureReason.InvalidArgument),
        Spec(RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument),
        Spec(RefusalCodes.AssessInvocationInconsistent, FailureReason.Refused),
        Spec(RefusalCodes.AssessMeasurementsIncomplete, FailureReason.StoreInconsistent),
        Spec(RefusalCodes.AssessOutOfMemory, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.AssessParserKilled, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.AssessParserMemoryLimit, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.AssessUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.PanGlossSlotsBusy, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.AssessParserUnavailable, FailureReason.Refused,
            NextStep.PersonStep()),
        Spec(RefusalCodes.AssessUnsupportedKind, FailureReason.Refused),
        Spec(RefusalCodes.AssessWordsAmbiguous, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessWordsFileEmpty, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessWordsFileUnreadable, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessWordsFileNotText, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessWordsMultiWord, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessWordsFileTooLarge, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessWordsFileBadRow, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(RefusalCodes.AssessInvalidReplacement, FailureReason.InvalidArgument),
        Spec(RefusalCodes.AssessNoStoreIncompatible, FailureReason.InvalidArgument),
    ];
}
