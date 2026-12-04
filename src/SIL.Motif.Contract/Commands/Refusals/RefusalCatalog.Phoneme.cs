using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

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
