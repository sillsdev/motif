using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>Deleting a sense with owned sub-senses or examples requires explicit <c>cascade: true</c> confirmation.</summary>
    public const string DeleteSenseCascadeRequired = "delete-sense.cascade-required";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsDeleteSense() =>
    [
        Spec(RefusalCodes.DeleteSenseCascadeRequired, FailureReason.Refused,
            Command("compose-delete-sense", Caller("project"), ("draft", NextArg.Fact("draftName")))),
    ];
}
