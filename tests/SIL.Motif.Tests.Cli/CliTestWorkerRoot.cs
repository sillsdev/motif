using SIL.Motif.Host;
using System.IO;
using System.Runtime.CompilerServices;
using SIL.Motif.Worker;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

internal static class CliTestWorkerRoot
{
    private static readonly string Root = Path.Combine(
        SIL.Motif.Tests.TestFixtures.TestTempDirectory.RunRoot, "SIL.Motif.Tests.Cli.Worker", Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Install()
    {
        Directory.CreateDirectory(Root);
        Environment.SetEnvironmentVariable(MotifSettings.WorkerRoot, Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
        };
    }
}
