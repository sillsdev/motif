using SIL.Motif.Host;
using System.Diagnostics;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// A runner whose machine database disappears reports it and exits, rather than dying from an unhandled
/// exception, which Windows would surface as a crash dialog nobody can answer.
/// </summary>
public sealed class RunnerMachineDatabaseLossTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-runner-db-loss-" + Guid.NewGuid().ToString("N"));
    private TestChild? _runner;

    [Fact]
    public async Task ARunnerWhoseRootIsDeletedReportsItAndExitsWithTheEscapedFailureCode()
    {
        Directory.CreateDirectory(_root);
        var start = new ProcessStartInfo(BuildOutput.Worker)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--idle-ms");
        start.ArgumentList.Add("120000");
        start.Environment[MotifSettings.WorkerRoot] = _root;
        start.Environment[RunnerOptions.NamespaceVariable] = "motif-db-loss-" + Guid.NewGuid().ToString("N");
        _runner = TestChildren.Start(start);
        // Deleting before the database opens would let the runner recreate it.
        var database = Path.Combine(_root, "motif.db");
        Assert.True(Wait.For(() => File.Exists(database), TimeSpan.FromSeconds(20)),
            "The runner never opened its machine database.");

        DeleteWithRetry(_root);

        await Wait.Bound(_runner.Exited, "the runner to exit after its machine database was deleted", Wait.Scaled(TimeSpan.FromSeconds(30)));
        Assert.False(string.IsNullOrWhiteSpace(await _runner.Output), "The runner never started.");
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.StoreInconsistent), _runner.ExitCode);
        Assert.Contains("machine database", await _runner.Error, StringComparison.OrdinalIgnoreCase);
    }

    // The runner holds its files only while a sweep touches them, so a deletion succeeds between sweeps.
    private static void DeleteWithRetry(string path)
    {
        Exception? last = null;
        var deleted = Wait.For(() =>
        {
            try { Directory.Delete(path, recursive: true); return true; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                last = exception;
                return false;
            }
        }, TimeSpan.FromSeconds(20));
        if (!deleted) throw new IOException("The runner kept its files open.", last);
    }

    public void Dispose()
    {
        _runner?.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
