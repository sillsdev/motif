using SIL.Motif.Commands;
using SIL.Motif.Host;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;

namespace SIL.Motif.FaultHost;

/// <summary>
/// Runs the Motif CLI, or the background runner, in this process with the named test faults set, so a child-process
/// test reaches a fault point without the product reading a test switch from its environment.
/// </summary>
/// <remarks>
/// As the CLI: <c>motif-fault-host [--no-runner] [--worker-exe path] [--cleanup-ms n] [--least-turn-ms n] [--source-index-read-marker path] [--hold-apply-lease path] [--fail-live-apply-writing-system path] [--fail-receipt-write path] [--fail-after-receipt path] [--fail-writing-system name] [--hold-at-store-step name marker-path] -- cli arguments</c>.
/// As the runner the CLI starts (its <c>--worker-exe</c> names this program): the same faults, one per line, in
/// <see cref="WorkerFaultsVariable"/>, which only this program reads; the arguments are the runner's own.
/// </remarks>
internal static class Program
{
    internal const string WorkerFaultsVariable = "FAULT_HOST_WORKER_FAULTS";

    private static int Main(string[] args)
    {
        var separator = Array.IndexOf(args, "--");
        var workerFaults = Environment.GetEnvironmentVariable(WorkerFaultsVariable);
        var asWorker = separator < 0 && !string.IsNullOrEmpty(workerFaults);
        var faults = asWorker ? workerFaults!.Split('\n') : separator < 0 ? args : args[..separator];
        var scopes = new List<IDisposable>();
        try
        {
            for (var index = 0; index < faults.Length; index++)
            {
                switch (faults[index])
                {
                    case "--no-runner":
                        scopes.Add(TestPoints.SuppressKick.Set(true));
                        break;
                    case "--worker-exe":
                        scopes.Add(TestPoints.WorkerExecutable.Set(Value(faults, ref index)));
                        break;
                    case "--least-turn-ms":
                        scopes.Add(TestPoints.LeastTurnMilliseconds.Set(int.Parse(Value(faults, ref index))));
                        break;
                    case "--cleanup-ms":
                        scopes.Add(TestPoints.TerminalCleanupMilliseconds.Set(int.Parse(Value(faults, ref index))));
                        break;
                    case "--source-index-read-marker":
                        scopes.Add(TestPoints.SourceIndexReadMarker.Set(Value(faults, ref index)));
                        break;
                    case "--hold-apply-lease":
                        scopes.Add(TestPoints.HoldApplyLeaseFor.Set(Value(faults, ref index)));
                        break;
                    case "--fail-live-apply-writing-system":
                        scopes.Add(TestPoints.FailLiveApplyWritingSystemFor.Set(Value(faults, ref index)));
                        break;
                    case "--fail-receipt-write":
                        scopes.Add(TestPoints.FailReceiptWriteFor.Set(Value(faults, ref index)));
                        break;
                    case "--fail-after-receipt":
                        scopes.Add(TestPoints.FailAfterReceiptFor.Set(Value(faults, ref index)));
                        break;
                    case "--fail-writing-system":
                        scopes.Add(TestPoints.FailWritingSystemFor.Set(Value(faults, ref index)));
                        break;
                    case "--hold-at-store-step":
                        var step = Value(faults, ref index);
                        var reachedMarker = Value(faults, ref index);
                        scopes.Add(MotifSqliteStore.StepHook.Set(reached =>
                        {
                            if (reached != step) return;
                            File.WriteAllText(reachedMarker, reached);
                            Thread.Sleep(Timeout.Infinite);
                        }));
                        break;
                    case "--hold-at-restore-step":
                        var restoreStep = Value(faults, ref index);
                        var restoreMarker = Value(faults, ref index);
                        scopes.Add(StoreBackupCommand.StepHook.Set(reached =>
                        {
                            if (reached != restoreStep) return;
                            File.WriteAllText(restoreMarker, reached);
                            Thread.Sleep(Timeout.Infinite);
                        }));
                        break;
                    default:
                        InvocationOutput.Notice(NoticeKinds.Error, "motif-fault-host: unknown fault '" + faults[index] + "'.");
                        return 64;
                }
            }

            // The product's runner is a level up: this program's own folder holds none.
            if (!faults.Contains("--worker-exe"))
                scopes.Add(TestPoints.WorkerExecutable.Set(Path.GetFullPath(Path.Combine(
                    AppContext.BaseDirectory, "..", InstallLayout.ExecutableName("SIL.Motif.Worker")))));

            if (asWorker) return SIL.Motif.Worker.Program.Main(args).GetAwaiter().GetResult();
            if (separator < 0)
            {
                InvocationOutput.Notice(NoticeKinds.Error, "motif-fault-host: the CLI arguments must follow a '--'.");
                return 64;
            }

            return SIL.Motif.Cli.Program.Main(args[(separator + 1)..]);
        }
        finally
        {
            foreach (var scope in scopes) scope.Dispose();
        }
    }

    private static string Value(string[] faults, ref int index) =>
        ++index < faults.Length ? faults[index] : throw new ArgumentException("motif-fault-host: '" + faults[index - 1] + "' needs a value.");
}
