using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using System;
using System.Diagnostics;
using System.IO;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using SIL.Motif.Commands.Catalog;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The defect ADR 0023 decision 2 exists to close: <c>--store</c> defaulted to <c>./.motif</c>, so a
/// Proposal's address was the working directory a command happened to run from rather than the
/// project it was about. These pin that the paired database is derived from <c>--project</c> alone.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class StoreDerivedFromProjectTests : IDisposable
{
    private readonly string _projectDir =
        Path.Combine(Path.GetTempPath(), "motif-store-location-" + Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot =
        Path.Combine(Path.GetTempPath(), "motif-store-worker-" + Guid.NewGuid().ToString("N"));
    private readonly string _fwDataPath;
    private readonly string _cwdA;
    private readonly string _cwdB;

    public StoreDerivedFromProjectTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_workerRoot);
        using (var scratch = pristine.NewScratch())
        {
            SeededGdrs.Seed(scratch);
            new FwDataProjectLoader().Save(scratch);
            var source = Path.GetDirectoryName(scratch.ProjectId.Path)!;
            foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(_projectDir, Path.GetRelativePath(source, directory)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(_projectDir, Path.GetRelativePath(source, file)));
            _fwDataPath = Path.Combine(_projectDir, Path.GetFileName(scratch.ProjectId.Path));
        }

        _cwdA = Path.Combine(_projectDir, "cwd-a");
        _cwdB = Path.Combine(_projectDir, "cwd-b");
        Directory.CreateDirectory(_cwdA);
        Directory.CreateDirectory(_cwdB);
    }

    public void Dispose()
    {
        try { Directory.Delete(_projectDir, recursive: true); }
        catch { /* best-effort cleanup */ }
        try { Directory.Delete(_workerRoot, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void DatabasePathFor_ResolvesTheSamePath_RegardlessOfTheCallersWorkingDirectory()
    {
        var originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(_cwdA);
            var fromCwdA = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));

            Directory.SetCurrentDirectory(_cwdB);
            var fromCwdB = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));

            Assert.Equal(fromCwdA, fromCwdB);
            Assert.Equal(Path.Combine(_projectDir, Path.GetFileNameWithoutExtension(_fwDataPath) + ".motif.db"), fromCwdA);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }
    }

    [Fact]
    public void AProposalCommittedFromOneWorkingDirectory_IsVisibleFromAnother()
    {
        var target = CanonicalId.Mint().Value;

        Assert.Equal(
            0,
            RunCli(_cwdA, $"new --project \"{_fwDataPath}\" --draft d --label \"a label\"").ExitCode);
        Assert.Equal(
            0,
            RunCli(
                _cwdB,
                $"add-set-gloss --project \"{_fwDataPath}\" --draft d --target {target} --ws en --text hi --guide GDR-1")
                .ExitCode);
        Assert.Equal(
            0,
            RunCli(_cwdA, $"label --project \"{_fwDataPath}\" --draft d \"a short description\"").ExitCode);
        Assert.True(DraftRationale.Write(_fwDataPath, SIL.Motif.Host.MotifProductVersion.CurrentText, "d",
            "an extended explanation").Succeeded);

        var finalize = RunCli(_cwdA, $"finalize --project \"{_fwDataPath}\" --draft d");
        Assert.Equal(0, finalize.ExitCode);
        var proposalId = ExtractProposalId(finalize.Output);

        var listFromB = RunCli(_cwdB, $"proposals --project \"{_fwDataPath}\" --include-set-aside");
        Assert.Equal(0, listFromB.ExitCode);
        Assert.Contains(proposalId, listFromB.Output);

        var showFromB = RunCli(_cwdB, $"show --project \"{_fwDataPath}\" {proposalId}");
        Assert.Equal(0, showFromB.ExitCode);
        Assert.Contains(proposalId, showFromB.Output);

        // The Proposal lives beside the project, not in either working directory a command ran from.
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
        Assert.NotEqual(Path.GetFullPath(_projectDir), Path.GetFullPath(_workerRoot));
        Assert.True(File.Exists(databasePath));
        Assert.False(File.Exists(Path.Combine(_workerRoot, Path.GetFileNameWithoutExtension(_fwDataPath) + ".motif.db")));
    }

    /// <summary>
    /// The break the ADR 0023 amendment records: <c>source add --bundle</c> writing a corpus keyed by the
    /// working directory while <c>promote-gloss</c> reads the corpus keyed by the project would make a
    /// corpus invisible the moment the two commands run from different directories. Both are keyed by
    /// <c>--project</c> alone, so the corpus is visible from anywhere.
    /// </summary>
    [Fact]
    public void ACorpusAddedFromOneWorkingDirectory_IsVisibleToPromoteGlossFromAnother()
    {
        var target = CanonicalId.Mint().Value;

        File.WriteAllText(Path.Combine(_cwdA, "doc.txt"), "kaon bahaan");
        File.WriteAllText(Path.Combine(_cwdA, "bundle.json"),
            "{\"corpusId\":\"wiki-testlang\",\"origin\":{\"description\":\"Testlang dump\",\"retrievedUtc\":\"2026-10-01T00:00:00Z\",\"licence\":\"CC0\"}," +
            "\"tokenisation\":{\"method\":\"whitespace-and-punctuation\",\"version\":\"1\"}," +
            "\"documents\":[{\"documentId\":\"d1\",\"title\":\"One\",\"source\":\"doc.txt\",\"licence\":\"CC0\"}]}");
        var addCorpus = RunCli(_cwdA, $"source add --project \"{_fwDataPath}\" wiki-testlang --name Wiki --kind corpus --path doc.txt --bundle bundle.json");
        Assert.True(addCorpus.ExitCode == 0, addCorpus.Error + addCorpus.Output);

        Assert.Equal(0, RunCli(_cwdB, $"new --project \"{_fwDataPath}\" --draft d").ExitCode);

        var promote = RunCli(
            _cwdB,
            $"promote-gloss --project \"{_fwDataPath}\" --draft d --target {target} --ws en --text hello " +
            "--guide GDR-1 --corpus wiki-testlang");

        Assert.True(promote.ExitCode == 0, promote.Error + promote.Output);
        Assert.Contains("promoted from corpus 'wiki-testlang'", promote.Output);
    }

    private static string ExtractProposalId(string output)
    {
        const string marker = "-> Proposal ";
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find '{marker}' in output: {output}");
        start += marker.Length;
        var end = output.IndexOf(' ', start);
        Assert.True(end > start, $"Could not parse proposalId from output: {output}");
        return output.Substring(start, end - start);
    }

    private (int ExitCode, string Output, string Error) RunCli(string workingDirectory, string arguments)
    {
        var executable = BuildOutput.Cli;
        var start = new ProcessStartInfo(executable)
        {
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";

        CliProcess.IsolateSlots(start);
        using var process = Process.Start(start)!;
        // Both pipes drain concurrently: a sequential read deadlocks past the pipe buffer.
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        Assert.True(process.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(30)).TotalMilliseconds),
            "The CLI process did not exit within 30 minutes (scaled by MOTIF_TEST_DEADLINE_SCALE).");
        return (process.ExitCode, output, error);
    }
}
