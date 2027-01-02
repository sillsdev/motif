using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The id named in <c>entry</c> is missing or does not name a lexical entry.</summary>
    public const string ReclassifyEntryInvalidEntry = "reclassify-entry.invalid-entry";
    /// <summary>The target stem analysis is missing, not a stem analysis, does not belong to the entry, or is ambiguous without <c>msa</c>.</summary>
    public const string ReclassifyEntryInvalidMsa = "reclassify-entry.invalid-msa";
    /// <summary>The target stem analysis has no part of speech, so no inflection class can be checked against it.</summary>
    public const string ReclassifyEntryMissingPartOfSpeech = "reclassify-entry.missing-part-of-speech";
    /// <summary>The target stem analysis's current inflection class differs from <c>expectedInflectionClass</c>.</summary>
    public const string ReclassifyEntryInflectionClassMismatch = "reclassify-entry.inflection-class-mismatch";
    /// <summary>The desired inflection class is missing, not an inflection class, or does not belong to the analysis's part of speech or an ancestor.</summary>
    public const string ReclassifyEntryInvalidInflectionClass = "reclassify-entry.invalid-inflection-class";
    /// <summary>An id in <c>retireAllomorphs</c> is duplicated, names the lexeme form, does not belong to the entry's alternate forms, or is not a stem allomorph.</summary>
    public const string ReclassifyEntryUnknownAllomorph = "reclassify-entry.unknown-allomorph";
    /// <summary>An alternate form in <c>retireAllomorphs</c> is still referenced by another object.</summary>
    public const string ReclassifyEntryAllomorphInUse = "reclassify-entry.allomorph-in-use";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsReclassifyEntry() =>
    [
        Spec(RefusalCodes.ReclassifyEntryInvalidEntry, FailureReason.Refused),
        Spec(RefusalCodes.ReclassifyEntryInvalidMsa, FailureReason.Refused),
        Spec(RefusalCodes.ReclassifyEntryMissingPartOfSpeech, FailureReason.Refused),
        Spec(RefusalCodes.ReclassifyEntryInflectionClassMismatch, FailureReason.Refused),
        Spec(RefusalCodes.ReclassifyEntryInvalidInflectionClass, FailureReason.Refused),
        Spec(RefusalCodes.ReclassifyEntryUnknownAllomorph, FailureReason.Refused),
        Spec(RefusalCodes.ReclassifyEntryAllomorphInUse, FailureReason.Refused),
    ];
}
