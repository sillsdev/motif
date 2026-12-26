using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class WorkerStopCommandTests : IDisposable
{
    // Fake pids exceed real ones so none equals the test host's own pid, which is never stopped.
    private const string Started = "2026-11-20T10:00:00.0000000+00:00";
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.Parse(Started);

    private readonly string _root =
        MachineScope.UniqueScratch("motif-worker-stop-");

    public WorkerStopCommandTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void AProjectNamedStopsEveryRunnerHoldingItsStoreAndRemovesTheirRecords()
    {
        var project = Project("held");
        var store = Path.Combine(_root, "held.motif.db");
        WriteHolder(store, 9004101, "build-a", "/root/a", Started);
        WriteHolder(store, 9004102, "build-b", "/root/b", "2026-11-20T11:00:00.0000000+00:00");
        var processes = new FakeProcesses
        {
            Names = { [9004101] = "SIL.Motif.Worker", [9004102] = "SIL.Motif.Worker" },
            Starts = { [9004102] = StartedAt.AddHours(1) },
        };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([9004101, 9004102], processes.Terminated);
        Assert.Equal([("build-a", "/root/a", "stopped"), ("build-b", "/root/b", "stopped")],
            stopped.Value!.Workers.Select(worker => (worker.Build, worker.Root, worker.Outcome)));
        Assert.Empty(Directory.GetFiles(_root, "*.holder-*"));
    }

    [Fact]
    public void WithNoProjectItStopsTheRunnerTheWorkerRootRecords()
    {
        const int pid = 9004001;
        File.WriteAllText(RunnerIdentity.PathFor(_root), pid + "\nthe build\n" + Started);
        var processes = new FakeProcesses { Names = { [pid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([pid], processes.Terminated);
        var worker = Assert.Single(stopped.Value!.Workers);
        Assert.Equal(("the build", _root, "stopped"), (worker.Build, worker.Root, worker.Outcome));
    }

    [Fact]
    public void ARecordedPidThatIsNoLongerARunnerIsLeftAlone()
    {
        var project = Project("reused");
        var store = Path.Combine(_root, "reused.motif.db");
        WriteHolder(store, 9004201, "build-a", "/root/a", Started);
        var processes = new FakeProcesses { Names = { [9004201] = "bash" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Empty(processes.Terminated);
        Assert.Equal("skipped", Assert.Single(stopped.Value!.Workers).Outcome);
    }

    [Fact]
    public void ALivePidWhoseStartTimeDiffersIsSkippedWithAReasonAndAKillHintAndKeepsItsRecord()
    {
        var project = Project("recycled");
        var store = Path.Combine(_root, "recycled.motif.db");
        WriteHolder(store, 9004401, "build-a", "/root/a", Started);
        var processes = new FakeProcesses { Names = { [9004401] = "SIL.Motif.Worker" }, Starts = { [9004401] = StartedAt.AddHours(3) } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Empty(processes.Terminated);
        var worker = Assert.Single(stopped.Value!.Workers);
        Assert.Equal("skipped", worker.Outcome);
        Assert.Contains("process identity changed (pid reused or clock stepped)", worker.Note);
        Assert.Contains("kill 9004401", worker.Note);
        Assert.Contains("taskkill /PID 9004401 /F", worker.Note);
        Assert.Single(Directory.GetFiles(_root, "*.holder-*"));
    }

    [Fact]
    public void AReusedPidInTheRunnerIdentityIsSkippedAndTheRecordKept()
    {
        File.WriteAllText(RunnerIdentity.PathFor(_root), "9004402\nthe build\n" + Started);
        var processes = new FakeProcesses { Names = { [9004402] = "SIL.Motif.Worker" }, Starts = { [9004402] = StartedAt.AddDays(1) } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(), _root, processes);

        Assert.Empty(processes.Terminated);
        Assert.Equal("skipped", Assert.Single(stopped.Value!.Workers).Outcome);
        Assert.True(File.Exists(RunnerIdentity.PathFor(_root)));
    }

    [Fact]
    public void ARecordWithoutAParseableStartTimeOnALivePidIsRefusedWithAKillHintAndKept()
    {
        var project = Project("legacy");
        var store = Path.Combine(_root, "legacy.motif.db");
        WriteHolder(store, 9004403, "build-a", "/root/a", "unknown");
        var processes = new FakeProcesses { Names = { [9004403] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.Empty(processes.Terminated);
        Assert.Equal(RefusalCodes.WorkerStopFailed, stopped.Refusal!.Code);
        Assert.Equal("9004403", stopped.Refusal.Facts["pids"]);
        Assert.Contains("SIL.Motif.Worker", stopped.Refusal.Message);
        Assert.Contains("kill 9004403", stopped.Refusal.Message);
        Assert.Contains("taskkill /PID 9004403 /F", stopped.Refusal.Message);
        Assert.Single(Directory.GetFiles(_root, "*.holder-*"));
    }

    [Fact]
    public void AProcessWhoseStartTimeCannotBeReadIsRefusedNotKilled()
    {
        var project = Project("opaque");
        var store = Path.Combine(_root, "opaque.motif.db");
        WriteHolder(store, 9004404, "build-a", "/root/a", Started);
        var processes = new FakeProcesses { Names = { [9004404] = "SIL.Motif.Worker" } };
        processes.Unreadable.Add(9004404);

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.Empty(processes.Terminated);
        Assert.Equal(RefusalCodes.WorkerStopFailed, stopped.Refusal!.Code);
        Assert.Equal("9004404", stopped.Refusal.Facts["pids"]);
    }

    [Fact]
    public void TheParentProcessIsNeverStopped()
    {
        var project = Project("parent");
        var store = Path.Combine(_root, "parent.motif.db");
        WriteHolder(store, 9004405, "build-a", "/root/a", Started);
        var processes = new FakeProcesses { Names = { [9004405] = "SIL.Motif.Worker" }, Parent = 9004405 };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.Empty(processes.Terminated);
        Assert.Equal("skipped", Assert.Single(stopped.Value!.Workers).Outcome);
    }

    [Fact]
    public void NoRunnerIsASuccessWithNothingStopped()
    {
        var project = Project("idle");

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), _root, new FakeProcesses());

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Empty(stopped.Value!.Workers);
    }

    [Fact]
    public void AProjectNamedAlsoStopsARunnerOfAnotherBuildOnTheWorkerRootThatHoldsNoStoreRecord()
    {
        var project = Project("otherbuild");
        const int pid = 9004501;
        File.WriteAllText(RunnerIdentity.PathFor(_root), pid + "\nthe old build\n" + Started);
        var processes = new FakeProcesses { Names = { [pid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([pid], processes.Terminated);
        var worker = Assert.Single(stopped.Value!.Workers);
        Assert.Equal((pid, "the old build", _root, "stopped"), (worker.Pid, worker.Build, worker.Root, worker.Outcome));
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
    }

    [Fact]
    public void AProjectNamedAlsoStopsASameBuildRunnerOnTheWorkerRootThatHoldsNoStoreRecord()
    {
        var project = Project("samebuild");
        const int pid = 9004502;
        File.WriteAllText(RunnerIdentity.PathFor(_root), pid + "\n" + RunnerIdentity.BuildId + "\n" + Started);
        var processes = new FakeProcesses { Names = { [pid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([pid], processes.Terminated);
        var worker = Assert.Single(stopped.Value!.Workers);
        Assert.Equal((pid, RunnerIdentity.BuildId, _root, "stopped"),
            (worker.Pid, worker.Build, worker.Root, worker.Outcome));
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
    }

    [Fact]
    public void WithNoProjectItRemovesHolderFilesForTheStoppedPidOnKnownProjects()
    {
        const int stoppedPid = 9004601;
        const int otherPid = 9004602;
        var p1 = Project("known1");
        var p2 = Project("known2");
        var store1 = Path.Combine(_root, "known1.motif.db");
        var store2 = Path.Combine(_root, "known2.motif.db");
        using (var machine = MachineDatabase.Open(_root))
        {
            var registry = new KnownProjectRegistry(machine);
            registry.Record("ws-known-1", p1, DateTimeOffset.UtcNow);
            registry.Record("ws-known-2", p2, DateTimeOffset.UtcNow);
        }
        File.WriteAllText(RunnerIdentity.PathFor(_root), stoppedPid + "\n" + RunnerIdentity.BuildId + "\n" + Started);
        WriteHolder(store1, stoppedPid, RunnerIdentity.BuildId, _root, Started);
        WriteHolder(store2, stoppedPid, RunnerIdentity.BuildId, _root, Started);
        WriteHolder(store1, otherPid, "other-build", "/other/root", Started);
        var processes = new FakeProcesses { Names = { [stoppedPid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([stoppedPid], processes.Terminated);
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
        Assert.False(File.Exists(StoreHolder.PathFor(store1, stoppedPid)));
        Assert.False(File.Exists(StoreHolder.PathFor(store2, stoppedPid)));
        Assert.True(File.Exists(StoreHolder.PathFor(store1, otherPid)));
    }

    [Fact]
    public void WithNoProjectItKeepsAForeignHostHolderFileWithTheSamePid()
    {
        const int stoppedPid = 9004604;
        var p1 = Project("shared1");
        var store1 = Path.Combine(_root, "shared1.motif.db");
        using (var machine = MachineDatabase.Open(_root))
            new KnownProjectRegistry(machine).Record("ws-shared-1", p1, DateTimeOffset.UtcNow);
        File.WriteAllText(RunnerIdentity.PathFor(_root), stoppedPid + "\n" + RunnerIdentity.BuildId + "\n" + Started);
        WriteHolder(store1, stoppedPid, RunnerIdentity.BuildId, _root, Started, host: "other-host|linux|ns-other");
        var processes = new FakeProcesses { Names = { [stoppedPid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([stoppedPid], processes.Terminated);
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
        Assert.True(File.Exists(StoreHolder.PathFor(store1, stoppedPid)));
    }

    [Fact]
    public void WithNoProjectAnInvalidKnownProjectRowDoesNotPreventPruningValidStoresOrRunnerIdentity()
    {
        const int stoppedPid = 9004605;
        var validProject = Project("validrow");
        var validStore = Path.Combine(_root, "validrow.motif.db");
        using (var machine = MachineDatabase.Open(_root))
        {
            new KnownProjectRegistry(machine).Record("ws-valid-row", validProject, DateTimeOffset.UtcNow);
            using var connection = machine.OpenConnection();
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO KnownProjects (WorkspaceKey, FullFwDataPath, LastSeenUtc, ProjectTag) " +
                "VALUES ('ws-bad-row', 'relative/not-fwdata.txt', $seen, NULL);";
            insert.Parameters.AddWithValue("$seen", DateTimeOffset.UtcNow.ToString("O"));
            insert.ExecuteNonQuery();
        }
        File.WriteAllText(RunnerIdentity.PathFor(_root), stoppedPid + "\n" + RunnerIdentity.BuildId + "\n" + Started);
        WriteHolder(validStore, stoppedPid, RunnerIdentity.BuildId, _root, Started);
        var processes = new FakeProcesses { Names = { [stoppedPid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([stoppedPid], processes.Terminated);
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
        Assert.False(File.Exists(StoreHolder.PathFor(validStore, stoppedPid)));
    }

    [Fact]
    public void WithNoProjectItStillStopsTheRunnerWhenTheMachineDatabaseIsUnreadable()
    {
        const int pid = 9004603;
        File.WriteAllText(MotifDataPaths.MachineDatabase(_root), "not a sqlite database");
        File.WriteAllText(RunnerIdentity.PathFor(_root), pid + "\n" + RunnerIdentity.BuildId + "\n" + Started);
        var processes = new FakeProcesses { Names = { [pid] = "SIL.Motif.Worker" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(), _root, processes);

        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        Assert.Equal([pid], processes.Terminated);
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
    }

    [Fact]
    public void ARootRecordWhosePidNowBelongsToAnotherProcessIsNotKilledAndItsRecordIsPruned()
    {
        var project = Project("stalepid");
        const int pid = 9004503;
        File.WriteAllText(RunnerIdentity.PathFor(_root), pid + "\nthe old build\n" + Started);
        var processes = new FakeProcesses { Names = { [pid] = "bash" } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), _root, processes);

        Assert.Empty(processes.Terminated);
        Assert.Equal("skipped", Assert.Single(stopped.Value!.Workers).Outcome);
        Assert.False(File.Exists(RunnerIdentity.PathFor(_root)));
    }

    [Fact]
    public void ARootRecordWhosePidWasReusedByAnotherRunnerStartIsNotKilled()
    {
        var project = Project("reusedroot");
        const int pid = 9004504;
        File.WriteAllText(RunnerIdentity.PathFor(_root), pid + "\nthe old build\n" + Started);
        var processes = new FakeProcesses { Names = { [pid] = "SIL.Motif.Worker" }, Starts = { [pid] = StartedAt.AddDays(2) } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), _root, processes);

        Assert.Empty(processes.Terminated);
        Assert.Equal("skipped", Assert.Single(stopped.Value!.Workers).Outcome);
        Assert.True(File.Exists(RunnerIdentity.PathFor(_root)));
    }

    [Fact]
    public void ARunnerThatDoesNotExitIsRefusedNamingItsPid()
    {
        var project = Project("stuck");
        var store = Path.Combine(_root, "stuck.motif.db");
        WriteHolder(store, 9004301, "build-a", "/root/a", Started);
        var processes = new FakeProcesses { Names = { [9004301] = "SIL.Motif.Worker" }, Survivors = { 9004301 } };

        var stopped = WorkerStopCommand.Run(new WorkerStopRequest(project), "/unused", processes);

        Assert.False(stopped.Succeeded);
        Assert.Equal(RefusalCodes.WorkerStopFailed, stopped.Refusal!.Code);
        Assert.Equal("9004301", stopped.Refusal.Facts["pids"]);
    }

    [Fact]
    public void AMissingProjectIsRefusedAsNotFound()
    {
        var stopped = WorkerStopCommand.Run(
            new WorkerStopRequest(Path.Combine(_root, "nope.fwdata")), "/unused", new FakeProcesses());

        Assert.Equal("project.not-found", stopped.Refusal!.Code);
    }

    private string Project(string name)
    {
        var path = Path.Combine(_root, name + ".fwdata");
        File.WriteAllText(path, "<languageproject/>");
        return path;
    }

    private static void WriteHolder(string store, int pid, string build, string root, string started,
        string? host = null) =>
        File.WriteAllText(StoreHolder.PathFor(store, pid),
            string.Join("\n", pid, build, root, started, "token", host ?? RunnerProcess.HostId));

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class FakeProcesses : IWorkerProcessControl
    {
        public Dictionary<int, string> Names { get; } = [];
        public Dictionary<int, DateTimeOffset> Starts { get; } = [];
        public HashSet<int> Unreadable { get; } = [];
        public int? Parent { get; init; }
        public int? ParentPid => Parent;
        public HashSet<int> Survivors { get; } = [];
        public List<int> Terminated { get; } = [];

        public DateTimeOffset? StartTimeOf(int pid) => Unreadable.Contains(pid) ? null : Starts.TryGetValue(pid, out var at) ? at : StartedAt;

        public string? NameOf(int pid) => Names.GetValueOrDefault(pid);

        public bool Terminate(int pid, TimeSpan patience)
        {
            Terminated.Add(pid);
            return !Survivors.Contains(pid);
        }
    }
}
