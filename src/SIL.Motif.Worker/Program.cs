using SIL.Motif.Host;

namespace SIL.Motif.Worker;

internal static class Program
{
    internal static Task<int> Main(string[] args)
    {
        CrashDialogs.Suppress();
        if (MemoryBudget.Start("motif-worker") is { } unusableBudget)
        {
            SIL.Motif.Host.Output.InvocationOutput.Notice(SIL.Motif.Host.Output.NoticeKinds.Error, unusableBudget);
            return Task.FromResult(2);
        }
        InterruptSignal.RestoreIfIgnored();
        SIL.Motif.Host.LcmUtils.FwDataProjectLoader.EnsureSldr();
        return WorkerRuntime.RunAsync(args);
    }
}
