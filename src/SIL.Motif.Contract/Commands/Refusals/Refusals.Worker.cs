using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A runner that <c>worker stop</c> ended did not exit within the wait.</summary>
    public const string WorkerStopFailed = "worker.stop-failed";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsWorker() =>
    [
        Spec(RefusalCodes.WorkerStopFailed, FailureReason.Refused,
            NextStep.PersonStep()),
    ];
}
