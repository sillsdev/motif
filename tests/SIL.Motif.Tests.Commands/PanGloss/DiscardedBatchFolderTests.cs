using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>Where a batch whose files are discarded puts them: in memory while they fit, else in its folder on disk.</summary>
public sealed class DiscardedBatchFolderTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-discarded-");
    private readonly string _project;

    public DiscardedBatchFolderTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "candidate.fwdata");
        File.WriteAllText(_project, "the fake parser never reads this.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ADiscardedBatchReadsTheProjectInPlaceAndKeepsItsFilesInMemory()
    {
        var memory = Path.Combine(_root, "memory");
        var onDisk = Path.Combine(_root, "runs", "run-1");
        using var ram = RamScratch.Use(memory);

        var completed = Assert.IsType<PanGlossOutcome.Completed>(await RunAsync(onDisk));

        var evidence = completed.BatchEvidence!;
        Assert.Equal(_project, evidence.SourcePath);
        Assert.Equal("run-1", evidence.InvocationId);
        Assert.StartsWith(memory, evidence.TsvPath, StringComparison.Ordinal);
        Assert.True(File.Exists(evidence.AnalysesPath));
        Assert.False(Directory.Exists(onDisk));

        completed.ArtifactLease!.Dispose();

        Assert.False(Directory.Exists(memory));
        Assert.True(File.Exists(_project));
    }

    [Fact]
    public async Task ABatchWithMoreWordsThanMemoryHoldsNeverTouchesItAndLaunchesOnce()
    {
        var memory = Path.Combine(_root, "memory");
        var onDisk = Path.Combine(_root, "runs", "run-2");
        var parser = FakeParser.CopyRecordingInvocations(_root);
        // One byte short of what a one-word batch is allowed to need.
        using var ram = RamScratch.Use(memory, capBytes: 4095);

        var completed = await RunAsync(onDisk, parser);

        using var lease = Assert.IsType<PanGlossOutcome.Completed>(completed).ArtifactLease;
        Assert.StartsWith(onDisk, ((PanGlossOutcome.Completed)completed).BatchEvidence!.TsvPath, StringComparison.Ordinal);
        Assert.False(Directory.Exists(memory));
        Assert.Single(FakeParser.Invocations(parser), command => command == "batch");
    }

    [Fact]
    public async Task ABatchThatFailsInMemoryIsNotLaunchedAgain()
    {
        var memory = Path.Combine(_root, "memory");
        var parser = FakeParser.CopyRecordingInvocations(_root);
        FakeParser.Behave(_root, new { Mode = "fail", ExitCode = 1 });
        using var ram = RamScratch.Use(memory);

        var outcome = await RunAsync(Path.Combine(_root, "runs", "run-3"), parser);

        Assert.IsType<PanGlossOutcome.Refused>(outcome);
        Assert.Single(FakeParser.Invocations(parser), command => command == "batch");
        Assert.False(Directory.Exists(memory));
    }

    [Fact]
    public async Task AFinishedDiscardedBatchIsKeptWhenItsDiagnosticsCannotBeWritten()
    {
        var onDisk = Path.Combine(_root, "runs", "run-4");
        var request = new PanGlossRequest.Batch(_project, ["motifa"], null, ArtifactDirectory: onDisk)
            { CollectAnalyses = true, StreamOutputs = true, Discarded = true };
        using var containment = PanGlossContainment.CreateJob();

        // A folder where the file belongs makes that one write fail.
        var outcome = await PanGlossInvoker.LaunchAsync(FakeParser.ExecutablePath, request, containment,
            TimeSpan.FromMinutes(1), CancellationToken.None,
            onStarted: _ => Directory.CreateDirectory(Path.Combine(onDisk, "stderr.txt")));

        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        using var lease = completed.ArtifactLease;
        Assert.True(File.Exists(completed.BatchEvidence!.TsvPath));
    }

    [Fact]
    public void AGrammarSnapshotGoesToMemoryOnlyWhenTheProjectIsSmallEnoughForTheFolder()
    {
        var memory = Path.Combine(_root, "memory");
        var disk = Path.Combine(_root, "grammar-snapshot.json");

        using (RamScratch.Use(memory))
        using (var snapshot = RamScratch.ForSnapshot(_project, disk))
            Assert.StartsWith(memory, snapshot.FilePath, StringComparison.Ordinal);
        using (RamScratch.Use(memory, capBytes: 1))
        using (var snapshot = RamScratch.ForSnapshot(_project, disk))
            Assert.Equal(disk, snapshot.FilePath);
        Assert.False(Directory.Exists(memory));
    }

    private async Task<PanGlossOutcome> RunAsync(string onDisk, string? parser = null)
    {
        using var queue = new MachinePanGlossQueue(["Local\\MotifDiscardedTests-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser ?? FakeParser.ExecutablePath, queue);
        var request = new PanGlossRequest.Batch(_project, ["motifa"], null, ArtifactDirectory: onDisk)
            { CollectAnalyses = true, StreamOutputs = true, Discarded = true };
        return await invoker.RunAsync(request, "test:discarded", CancellationToken.None);
    }
}
