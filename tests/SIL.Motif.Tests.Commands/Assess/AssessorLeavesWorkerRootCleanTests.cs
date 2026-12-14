using System.Security.Cryptography;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>An Assess or Trial that fails, is cancelled or is discarded leaves the worker root as it found it.</summary>
public sealed class AssessorLeavesWorkerRootCleanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-clean-root-" + Guid.NewGuid().ToString("N"));
    private readonly string _worker;
    private readonly string _candidate;
    private readonly StatsCacheStore _paths;

    public AssessorLeavesWorkerRootCleanTests()
    {
        _worker = Path.Combine(_root, "worker");
        _candidate = Path.Combine(_root, "candidate");
        Directory.CreateDirectory(_candidate);
        File.WriteAllText(Path.Combine(_candidate, "project.fwdata"), "fake grammar bytes");
        _paths = new StatsCacheStore(WorkspaceOwnership.Bootstrap(_worker), Path.Combine(_root, "project.motif.db"));
        Directory.CreateDirectory(Path.Combine(_worker, "assessment-runs"));
        Directory.CreateDirectory(Path.Combine(_worker, "assessment-sources"));
        MachineDatabase.Open(_worker).Dispose();
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("killed")]
    public async Task AParserThatFailsLeavesTheRootUnchanged(string mode)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "failing-parser"));
        FakeParser.BehaveBesideExecutable(parser, mode == "fail" ? new { mode, exitCode = 3 } : new { mode });
        var before = Fingerprint();

        using var invoker = Invoker(parser);
        await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            new PanGlossAssessor(_paths, invoker).ProduceAsync(Scope(), _candidate, CancellationToken.None));

        Assert.Equal(before, Fingerprint());
    }

    [Fact]
    public async Task ACancelledRunLeavesTheRootUnchanged()
    {
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "held-parser"));
        FakeParser.BehaveBesideExecutable(parser, new
        {
            streamProgress = true,
            holdEachWordUntil = Path.Combine(_root, "never-released"),
            words = new[] { new { word = "motifa", outcome = "complete", elapsedMs = 5 } },
        });
        var before = Fingerprint();
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var invoker = Invoker(parser);
        var run = new PanGlossAssessor(_paths, invoker).ProduceAsync(Scope(), _candidate, _ => started.TrySetResult(), stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        Assert.Equal(before, Fingerprint());
    }

    [Fact]
    public async Task ARunDiscardedAfterItsParseLeavesTheRootUnchanged()
    {
        var before = Fingerprint();

        using var invoker = Invoker();
        var produced = await new PanGlossAssessor(_paths, invoker).ProduceAsync(Scope(), _candidate, CancellationToken.None);
        Assert.NotEqual(before, Fingerprint());
        foreach (var lease in produced.Select(item => item.ArtifactLease).OfType<AssessmentArtifactLease>().Distinct())
            lease.Dispose();

        Assert.Equal(before, Fingerprint());
    }

    [Fact]
    public async Task ARetainedRunKeepsItsSourceAndRun()
    {
        using var invoker = Invoker();
        var produced = await new PanGlossAssessor(_paths, invoker).ProduceAsync(Scope(), _candidate, CancellationToken.None);
        var during = Fingerprint();
        foreach (var lease in produced.Select(item => item.ArtifactLease).OfType<AssessmentArtifactLease>().Distinct())
        {
            lease.Retain();
            lease.Dispose();
        }

        Assert.Equal(during, Fingerprint());
        Assert.Single(Directory.GetDirectories(Path.Combine(_worker, "assessment-sources")));
        Assert.Single(Directory.GetDirectories(Path.Combine(_worker, "assessment-runs")));
    }

    [Fact]
    public async Task ACleanupThatThrowsNeverReplacesTheOriginalFailure()
    {
        var parser = FakeParser.Copy(Path.Combine(_root, "failing-parser"));
        FakeParser.BehaveBesideExecutable(parser, new { mode = "fail", exitCode = 3 });
        using var invoker = Invoker(parser);

        var cleanup = new ThrowingCleanup(_paths);
        var trace = new List<string>();

        var failure = await Assert.ThrowsAsync<AssessorUnavailableException>(() =>
            new PanGlossAssessor(cleanup, invoker, trace.Add).ProduceAsync(Scope(), _candidate, CancellationToken.None));

        Assert.NotNull(failure);
        Assert.True(cleanup.MarkerDiscards > 0, "the throwing marker cleanup never ran");
        Assert.Contains(trace, line => line.Contains("run marker") && line.Contains("lock"));
        Assert.True(cleanup.SourceReleases > 0, "the throwing source release never ran");
        Assert.Contains(trace, line => line.Contains("unretained source") && line.Contains("store version"));
    }

    [Fact]
    public void ACleanupReportNeverReachesStandardErrorWhileTheProjectHasAStore()
    {
        var store = new StatsCacheStore(WorkspaceOwnership.Bootstrap(_worker), Path.Combine(_root, "project.motif.db"));
        Directory.CreateDirectory(Path.Combine(_root, "project.motif.log"));
        var original = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try { store.ReportCleanup("warning: cleanup-trace-marker-1593"); }
        finally { Console.SetError(original); }

        Assert.DoesNotContain("cleanup-trace-marker-1593", captured.ToString());
    }

    [Fact]
    public void ACleanupReportGoesToTheProjectLogBesideItsStore()
    {
        var store = new StatsCacheStore(WorkspaceOwnership.Bootstrap(_worker), Path.Combine(_root, "project.motif.db"));

        store.ReportCleanup("warning: a cleanup failed");

        Assert.Contains("warning: a cleanup failed", File.ReadAllText(Path.Combine(_root, "project.motif.log")));
    }

    [Fact]
    public void AnUnreadableMachineStoreMakesTheSourceReleaseALeftAloneNoOp()
    {
        var lines = new List<string>();
        var store = new StatsCacheStore(WorkspaceOwnership.Bootstrap(_worker), Path.Combine(_root, "project.motif.db"), lines.Add);
        var digest = new string('a', 64);
        var folder = Path.Combine(_worker, "assessment-sources", digest);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(_worker, "motif.db"), "not a store");

        store.ReleaseUnretainedSource(digest);

        Assert.Empty(lines);
        Assert.True(Directory.Exists(folder));
    }

    private sealed class ThrowingCleanup(StatsCacheStore inner) : IAssessorCachePathResolver
    {
        public int SourceReleases { get; private set; }

        public int MarkerDiscards { get; private set; }

        public string DirectoryFor(string invocationId) => inner.DirectoryFor(invocationId);

        public string? SharedArtifactDirectory => inner.SharedArtifactDirectory;

        public void ReleaseUnretainedSource(string sourceSha256)
        {
            SourceReleases++;
            throw new InvalidDataException("store version");
        }

        public void DiscardRunMarker(string directory)
        {
            MarkerDiscards++;
            throw new InvalidOperationException("lock");
        }
    }

    // Every path, length and hash under the worker root except the machine store, which changes when opened.
    private string Fingerprint() => string.Join('\n', Directory.EnumerateFileSystemEntries(_worker, "*", SearchOption.AllDirectories)
        .Where(path => !Path.GetFileName(path).StartsWith("motif.db", StringComparison.Ordinal))
        .Select(path => Path.GetRelativePath(_worker, path) + (File.Exists(path)
            ? "|" + new FileInfo(path).Length + "|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "/"))
        .Order(StringComparer.Ordinal));

    private static AssessmentScope.Words Scope() =>
        new(["motifa"], [AssessmentKind.ParseTime, AssessmentKind.ObjectTiming], TimeSpan.FromMilliseconds(700), 123);

    private static PanGlossInvoker Invoker(string? executable = null) => new(executable ?? FakeParser.ExecutablePath,
        new MachinePanGlossQueue(["Local\\MotifCleanRootTests-" + Guid.NewGuid().ToString("N")]));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
