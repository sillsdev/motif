using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The new parent of a part of speech is the category itself or one of its own subcategories.</summary>
    public const string EditPartOfSpeechParentCycle = "edit-part-of-speech-parent.cycle";
    /// <summary>The new parent already owns the part of speech, so nothing would move.</summary>
    public const string EditPartOfSpeechParentSameParent = "edit-part-of-speech-parent.same-parent";
    /// <summary>A set-stem-part-of-speech-by-query intent gave no condition, so it would select every stem.</summary>
    public const string SetStemPartOfSpeechByQueryNeedsCondition = "set-stem-part-of-speech-by-query.needs-condition";
    /// <summary>The query selects no stem.</summary>
    public const string SetStemPartOfSpeechByQueryMatchesNothing = "set-stem-part-of-speech-by-query.matches-nothing";
    /// <summary>Every stem the query selects already has the new part of speech, so nothing would change.</summary>
    public const string SetStemPartOfSpeechByQueryAlreadyThere = "set-stem-part-of-speech-by-query.already-there";
    /// <summary>The query selects a different number of stems than the intent expected.</summary>
    public const string SetStemPartOfSpeechByQueryCountDiffers = "set-stem-part-of-speech-by-query.count-differs";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCategoryEdits() =>
    [
        Spec(RefusalCodes.EditPartOfSpeechParentCycle, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.EditPartOfSpeechParentSameParent, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryNeedsCondition, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryMatchesNothing, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryAlreadyThere, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.SetStemPartOfSpeechByQueryCountDiffers, FailureReason.InvalidArgument, NextStep.Repeat()),
    ];
}
