using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A phoneme retire named a phoneme that something still uses; the detail lists each user.</summary>
    public const string PhonemeRetireInUse = "phoneme.retire-in-use";
    /// <summary>A phoneme retire with dropReferences could not remove the phoneme from every user; the detail lists each object that blocks it.</summary>
    public const string PhonemeRetireDropRefused = "phoneme.retire-drop-refused";
    /// <summary>A phoneme retire named a phoneme that is not in the first phoneme set.</summary>
    public const string PhonemeNotInInventory = "phoneme.not-in-inventory";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsPhoneme() =>
    [
        Spec(RefusalCodes.PhonemeRetireInUse, FailureReason.Refused,
            Command("show", Caller("project"), ("proposal", NextArg.Caller("draft")))),
        Spec(RefusalCodes.PhonemeRetireDropRefused, FailureReason.Refused,
            Command("show", Caller("project"), ("proposal", NextArg.Caller("draft")))),
        Spec(RefusalCodes.PhonemeNotInInventory, FailureReason.NotFound,
            Command("show", Caller("project"), ("proposal", NextArg.Caller("draft")))),
    ];
}
