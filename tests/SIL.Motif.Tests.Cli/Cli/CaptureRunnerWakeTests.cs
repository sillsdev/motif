using System;
using System.Collections.Generic;
using System.IO;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Pins when <c>baseline capture</c> wakes the job runner.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class CaptureRunnerWakeTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _workerRoot =
        MachineScope.Scratch("SIL.Motif.CaptureRunnerWakeTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_workerRoot, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AReusedCaptureWakesTheRunnerOnlyWhileAJobWaits()
    {
        var path = pristine.CopyProjectFile();

        // The foreground capture builds the Source index, and the next one queues what else a Baseline is owed.
        Capture(path, "--no-background");
        Capture(path);
        InStore(path, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Jobs SET Status = 'completed';";
            command.ExecuteNonQuery();
        });
        Assert.Equal(0, Capture(path));

        InStore(path, (database, workspaceKey) => new JobRepository(database).Create(
            CanonicalId.Mint("job/").Value, workspaceKey, "source-index", "{}",
            JobTimestamp.FormatUtc(DateTimeOffset.UtcNow)));
        Assert.Equal(1, Capture(path));
    }

    private static void InStore(string path, Action<MotifDatabase, string> work) =>
        Assert.True(ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, project) =>
        {
            work(database, ProjectWorkspaceKey.Compute(project));
            return CommandOutcome<string>.Success("");
        }).Succeeded);

    private int Capture(string path, params string[] flags)
    {
        Directory.CreateDirectory(_workerRoot);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var wakes = 0;
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MotifSettings.WorkerRoot] = _workerRoot,
        };
        var exit = global::SIL.Motif.Cli.Program.Run(["baseline", "capture", "--project", path, "--json", .. flags],
            output, error, environment, (_, _) => wakes++);
        Assert.True(exit == 0, error.ToString() + output);
        return wakes;
    }
}
