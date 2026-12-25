using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class ProcessRunnerLauncherTests(PristineProjectFixture pristine)
{
    private static readonly string[] RunnerVariables =
    [
        RunnerOptions.IdleVariable,
    ];

    [Fact]
    public async Task ALaunchedRunnerDrainsTheQueueUnderItsOwnRootWithoutProcessEnvironment()
    {
        var before = MotifVariables();
        Assert.All(RunnerVariables, name => Assert.Null(Environment.GetEnvironmentVariable(name)));
        // Only the isolation every test process sets; the launch arguments must win over it.
        Assert.Equal(ProcessRunnerEnvironmentInitializer.Namespace,
            Environment.GetEnvironmentVariable(RunnerOptions.NamespaceVariable));
        Assert.Equal(ProcessRunnerEnvironmentInitializer.Root,
            Environment.GetEnvironmentVariable(MotifSettings.WorkerRoot));
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString("launched-word", scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "launched-runner-root");
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var version = MotifProductVersion.CurrentText;
        var initial = PendingChanges.Load(new PendingChangesRequest(path, version)).Value!;
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, version, initial.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                CanonicalId.FromGuid(wordformId).Value, "launched-word")), TestActors.Person).Value!;

        await DraftTrials.RunAsync(path, pending.DraftId!, ["launched-word"], IsolatedRunner.Process(root));

        Assert.True(File.Exists(Path.Combine(root, "motif.db")), "The runner did not open its root's machine database.");
        Assert.Equal(before, MotifVariables());
    }

    [Fact]
    public void EveryRunnerSettingTravelsAsALaunchArgumentAndTheExecutableDoesNot()
    {
        var directory = MachineScope.UniqueScratch("motif-launch-arguments-");
        Directory.CreateDirectory(directory);
        try
        {
            var parser = Path.Combine(directory, FakeParser.ExecutableFileName);
            File.WriteAllText(parser, "");
            var executable = Path.Combine(directory, HostPlatform.IsWindows ? "runner.exe" : "runner");
            var options = new JobRunnerLaunchOptions(Path.Combine(directory, "root"), parser)
            {
                WorkerExecutable = executable,
                OwnerNamespace = "launch-namespace",
                IdleTimeout = TimeSpan.FromMilliseconds(1500),
                Lease = TimeSpan.FromMilliseconds(2500),
            };

            var arguments = ProcessRunnerLauncher.LaunchArguments(options).ToArray();
            var read = RunnerOptions.Read(arguments);

            Assert.Equal(options.Root, read.Root);
            Assert.Equal(parser, read.ParserPath);
            Assert.Equal("launch-namespace", read.OwnerNamespace);
            Assert.Equal(TimeSpan.FromMilliseconds(1500), read.IdleTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(2500), read.Lease);
            Assert.DoesNotContain(executable, arguments);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AConfiguredRunnerThatDoesNotExistIsNotStartedAndSaysSo()
    {
        var root = MachineScope.UniqueScratch("motif-missing-runner-");
        var launcher = new ProcessRunnerLauncher(IsolatedRunner.Options(root) with
        {
            WorkerExecutable = Path.Combine(root, "absent",
                HostPlatform.IsWindows ? "SIL.Motif.Worker.exe" : "SIL.Motif.Worker"),
        });
        var warnings = new List<string>();

        launcher.Start(Path.Combine(root, "project.fwdata"), warnings.Add);

        var warning = Assert.Single(warnings);
        Assert.Contains("does not exist", warning, StringComparison.Ordinal);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void ALiveRunnerFromAnotherBuildIsNamedAndWarnedAboutWhenAnotherLaunchFindsIt()
    {
        var root = MachineScope.UniqueScratch("motif-stale-runner-");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(RunnerIdentity.PathFor(root), Environment.ProcessId + "\nolder-build");
            var launcher = new ProcessRunnerLauncher(IsolatedRunner.Options(root) with
            {
                WorkerExecutable = Path.Combine(root, "absent", "SIL.Motif.Worker"),
            });
            var warnings = new List<string>();

            launcher.Start(Path.Combine(root, "project.fwdata"), warnings.Add);

            var stale = Assert.Single(warnings, warning => warning.Contains("older-build", StringComparison.Ordinal));
            Assert.Contains(Environment.ProcessId.ToString(), stale, StringComparison.Ordinal);
            Assert.Contains(RunnerIdentity.BuildId, stale, StringComparison.Ordinal);
            Assert.Contains("stop", stale, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ARunnerOfTheSameBuildOrOneThatIsGoneRaisesNoWarning()
    {
        var root = MachineScope.UniqueScratch("motif-same-runner-");
        Directory.CreateDirectory(root);
        try
        {
            RunnerIdentity.Publish(root);
            Assert.Null(RunnerIdentity.StaleWarning(root));
            File.WriteAllText(RunnerIdentity.PathFor(root), int.MaxValue + "\nolder-build");
            Assert.Null(RunnerIdentity.StaleWarning(root));
            File.Delete(RunnerIdentity.PathFor(root));
            Assert.Null(RunnerIdentity.StaleWarning(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ALiveRunnerWithADifferentMemoryBudgetIsWarnedAboutWhenRequestedBudgetDiffers()
    {
        var root = MachineScope.UniqueScratch("motif-budget-runner-");
        Directory.CreateDirectory(root);
        try
        {
            RunnerIdentity.Publish(root, 1L << 30);
            var launcher = new ProcessRunnerLauncher(IsolatedRunner.Options(root) with
            {
                WorkerExecutable = Path.Combine(root, "absent", "SIL.Motif.Worker"),
            });

            using (MotifSettings.Push((MotifSettings.MemoryBudget, "6G")))
            {
                var warnings = new List<string>();
                launcher.Start(Path.Combine(root, "project.fwdata"), warnings.Add);
                var mismatch = Assert.Single(warnings, warning => warning.Contains("MOTIF_MEMORY_BUDGET", StringComparison.Ordinal));
                Assert.Contains("1024 MB", mismatch, StringComparison.Ordinal);
                Assert.Contains("6144 MB", mismatch, StringComparison.Ordinal);
                Assert.Contains("motif worker stop", mismatch, StringComparison.Ordinal);
            }

            using (MotifSettings.Push((MotifSettings.MemoryBudget, "1G")))
            {
                var warnings = new List<string>();
                launcher.Start(Path.Combine(root, "project.fwdata"), warnings.Add);
                Assert.DoesNotContain(warnings, warning => warning.Contains("MOTIF_MEMORY_BUDGET", StringComparison.Ordinal));
            }

            using (MotifSettings.Push((MotifSettings.MemoryBudget, null)))
            {
                var warnings = new List<string>();
                launcher.Start(Path.Combine(root, "project.fwdata"), warnings.Add);
                Assert.DoesNotContain(warnings, warning => warning.Contains("MOTIF_MEMORY_BUDGET", StringComparison.Ordinal));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ALaunchedRunnerDoesNotInheritALockTheCallerHolds()
    {
        if (HostPlatform.IsWindows)
            return;
        var directory = MachineScope.UniqueScratch("motif-fd-leak-");
        Directory.CreateDirectory(directory);
        var lockFile = Path.Combine(directory, "caller.lock");
        File.WriteAllText(lockFile, "");
        var pidFile = Path.Combine(directory, "runner.pid");
        var runner = Path.Combine(directory, "SIL.Motif.Worker");
        File.WriteAllText(runner, "#!/bin/sh\necho $$ > '" + pidFile + ".tmp'\nmv '" + pidFile + ".tmp' '" + pidFile +
            "'\nexec sleep 60\n");
        File.SetUnixFileMode(runner, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Opened without O_CLOEXEC, as `flock <file> motif ...` leaves it.
        var descriptor = FdLock.Open(lockFile);
        Process? runnerProcess = null;
        try
        {
            Assert.True(descriptor >= 0, "The lock file did not open.");
            var launcher = new ProcessRunnerLauncher(IsolatedRunner.Options(Path.Combine(directory, "root")) with
            {
                WorkerExecutable = runner,
            });

            launcher.Start(Path.Combine(directory, "project.fwdata"));

            Wait.Until(() => File.Exists(pidFile), "The fake runner never started.", TimeSpan.FromSeconds(30));
            var runnerId = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);
            runnerProcess = Process.GetProcessById(runnerId);
            Assert.False(HoldsFile(runnerId, lockFile), "The runner inherited the caller's descriptor. Holders:\n" + HoldersOf(lockFile));
        }
        finally
        {
            try { runnerProcess?.Kill(); }
            catch (InvalidOperationException) { }
            runnerProcess?.Dispose();
            FdLock.Close(descriptor);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheDescriptorCheckSeesAChildThatDoesInheritTheFile()
    {
        if (HostPlatform.IsWindows)
            return;
        var directory = MachineScope.UniqueScratch("motif-fd-control-");
        Directory.CreateDirectory(directory);
        var lockFile = Path.Combine(directory, "caller.lock");
        File.WriteAllText(lockFile, "");
        var descriptor = FdLock.Open(lockFile);
        Process? child = null;
        try
        {
            Assert.True(descriptor >= 0, "The lock file did not open.");
            // Process.Start leaves a descriptor opened without O_CLOEXEC in the child.
            child = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
            Assert.True(HoldsFile(child.Id, lockFile), "The check missed an inherited descriptor. Holders:\n" + HoldersOf(lockFile));
        }
        finally
        {
            try { child?.Kill(); }
            catch (InvalidOperationException) { }
            child?.Dispose();
            FdLock.Close(descriptor);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static bool HoldsFile(int processId, string path)
    {
        var name = Path.GetFileName(path);
        if (HostPlatform.IsLinux)
        {
            return Directory.EnumerateFileSystemEntries($"/proc/{processId}/fd")
                .Select(entry => new FileInfo(entry).LinkTarget)
                .Any(target => target is not null && target.EndsWith("/" + name, StringComparison.Ordinal));
        }
        return RunLsof("-Fn -p " + processId.ToString(CultureInfo.InvariantCulture))
            .Split('\n').Any(line => line.StartsWith('n') && line.EndsWith("/" + name, StringComparison.Ordinal));
    }

    private static string HoldersOf(string path) => RunLsof("\"" + path + "\"");

    private static string RunLsof(string arguments)
    {
        return ToolProcess.Run(new ProcessStartInfo("lsof", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }).Output;
    }

    private static class FdLock
    {
        public static int Open(string path) => NativeCalls.OpenDescriptor(path);

        public static void Close(int descriptor)
        {
            if (descriptor >= 0)
                NativeCalls.CloseDescriptor(descriptor);
        }
    }

    /// <summary>Only the variables a launcher could set or leak, so sibling tests do not race it.</summary>
    private static SortedDictionary<string, string?> MotifVariables()
    {
        var variables = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in RunnerVariables.Append(RunnerOptions.NamespaceVariable).Append(MotifSettings.WorkerRoot))
            variables[name] = Environment.GetEnvironmentVariable(name);
        return variables;
    }
}
