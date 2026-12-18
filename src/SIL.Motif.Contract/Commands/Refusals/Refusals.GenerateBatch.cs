using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A generate --batch run could not read its batch file or the saved project, or write the artifact file or read PanGloss's rows.</summary>
    public const string GenerateBatchIo = "generate-batch.io";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGenerateBatch() =>
    [
        Spec(RefusalCodes.GenerateBatchIo, FailureReason.Refused),
    ];
}
