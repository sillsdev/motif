using SIL.Motif.Host;
using SIL.Motif.Host.Output;

namespace SIL.Motif.FaultHost;

/// <summary>
/// Runs the Motif CLI in this process with the named test faults set, so a child-process test reaches a fault point
/// without the product reading a test switch from its environment.
/// </summary>
/// <remarks>
/// Usage: <c>fault-host [--no-runner] [--worker-exe path] [--cleanup-ms n] [--source-index-read-marker path] -- cli arguments</c>.
/// </remarks>
internal static class Program
{
    private static int Main(string[] args)
    {
        var scopes = new List<IDisposable>();
        var index = 0;
        for (; index < args.Length && args[index] != "--"; index++)
        {
            switch (args[index])
            {
                case "--no-runner":
                    scopes.Add(TestPoints.SuppressKick.Set(true));
                    break;
                case "--worker-exe":
                    scopes.Add(TestPoints.WorkerExecutable.Set(Value(args, ref index)));
                    break;
                case "--cleanup-ms":
                    scopes.Add(TestPoints.TerminalCleanupMilliseconds.Set(int.Parse(Value(args, ref index))));
                    break;
                case "--source-index-read-marker":
                    scopes.Add(TestPoints.SourceIndexReadMarker.Set(Value(args, ref index)));
                    break;
                default:
                    InvocationOutput.Notice(NoticeKinds.Error, "fault-host: unknown fault '" + args[index] + "'.");
                    return 64;
            }
        }

        if (index == args.Length)
        {
            InvocationOutput.Notice(NoticeKinds.Error, "fault-host: the CLI arguments must follow a '--'.");
            return 64;
        }

        try
        {
            return SIL.Motif.Cli.Program.Main(args[(index + 1)..]);
        }
        finally
        {
            foreach (var scope in scopes) scope.Dispose();
        }
    }

    private static string Value(string[] args, ref int index) =>
        ++index < args.Length ? args[index] : throw new ArgumentException("fault-host: '" + args[index - 1] + "' needs a value.");
}
