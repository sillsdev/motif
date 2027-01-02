using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System;
using System.Diagnostics;
using System.IO;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Every invocation that names a project upserts it into the machine store's <c>KnownProjects</c> on the
/// way past (ADR 0023 decision 4) — there is no separate <c>motif register</c> verb.
/// </summary>
public sealed class KnownProjectRegistrationTests : IDisposable
{
    private readonly string _root =
        MachineScope.Scratch("motif-known-project-tests", Guid.NewGuid().ToString("N"));
    private readonly string _fwDataPath;
    private readonly string _workerRoot;

    public KnownProjectRegistrationTests()
    {
        Directory.CreateDirectory(_root);
        _fwDataPath = Path.Combine(_root, "Project.fwdata");
        File.WriteAllText(_fwDataPath, string.Empty);
        _workerRoot = Path.Combine(_root, "worker-root");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void AnUnusableMachineStoreWarnsRatherThanFailingTheVerbOrGoingQuiet()
    {
        // A directory where the machine database belongs: registration cannot succeed.
        Directory.CreateDirectory(Path.Combine(_workerRoot, "motif.db"));

        var result = Run($"new --project \"{_fwDataPath}\" --draft d");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("could not be recorded for background work", result.Error, StringComparison.Ordinal);
        // The sweep is what would have run this project's jobs, so the warning names that consequence.
        Assert.Contains("will not run until it is", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dry-run")]
    [InlineData("trial")]
    public void TwoCopiesOfTheSameProjectUnderOneWorkerRootAndLaneBothRegisterAndRun(string verb)
    {
        var xml = "<languageproject version=\"7000072\"><rt class=\"LangProject\" guid=\"" +
            Guid.NewGuid().ToString("D") + "\" ownerguid=\"\"><CurVernWss><Uni>swh</Uni></CurVernWss></rt></languageproject>";
        var scratch = Path.Combine(_root, "scratch", "swh", "swh.fwdata");
        var live = Path.Combine(_root, "live", "swh", "swh.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
        Directory.CreateDirectory(Path.GetDirectoryName(live)!);
        File.WriteAllText(scratch, xml);
        File.WriteAllText(live, xml);

        var first = Run($"{verb} --project \"{scratch}\" some-proposal", lane: "swh");
        Assert.DoesNotContain("project tag", first.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be recorded", first.Error, StringComparison.Ordinal);

        var second = Run($"{verb} --project \"{live}\" some-proposal", lane: "swh");
        Assert.DoesNotContain("project tag", second.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be recorded", second.Error, StringComparison.Ordinal);

        using var machine = MachineDatabase.Open(_workerRoot);
        var known = new KnownProjectRegistry(machine).List();
        Assert.Equal(2, known.Count);
        Assert.Contains(known, project => project.ProjectTag == "swh" &&
            string.Equals(project.FullFwDataPath, scratch, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(known, project => project.ProjectTag == "swh-2" &&
            string.Equals(project.FullFwDataPath, live, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("dry-run")]
    [InlineData("trial")]
    public void AJobVerbForAProjectWithAnInvalidFallbackFolderIsRefusedNamingTheFix(string verb)
    {
        var holder = Path.Combine(_root, "holder", "Holder.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(holder)!);
        File.WriteAllText(holder, string.Empty);
        using (var machine = MachineDatabase.Open(_workerRoot))
            new KnownProjectRegistry(machine).RecordWithTag("holder", holder, DateTimeOffset.UtcNow, "ceb");
        var invalid = Path.Combine(_root, "###", "Project.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(invalid)!);
        File.WriteAllText(invalid, "<languageproject version=\"7000072\"><rt class=\"LangProject\" guid=\"" +
            Guid.NewGuid().ToString("D") + "\" ownerguid=\"\"><CurVernWss><Uni>ceb</Uni></CurVernWss></rt></languageproject>");

        var result = Run($"{verb} --project \"{invalid}\" some-proposal");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("'###'", result.Error, StringComparison.Ordinal);
        Assert.Contains("motif project tag --set", result.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was queued", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoSameLanguageProjectsInMixedCaseFoldersBothRunWithoutSettingATag()
    {
        string Make(string parent)
        {
            var path = Path.Combine(_root, parent, "MotifSyntheticTurkic", "MotifSyntheticTurkic.fwdata");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "<languageproject version=\"7000072\"><rt class=\"LangProject\" guid=\"" +
                Guid.NewGuid().ToString("D") + "\" ownerguid=\"\"><CurVernWss><Uni>tur</Uni></CurVernWss></rt></languageproject>");
            return path;
        }

        foreach (var project in new[] { Make("app"), Make("cli"), Make("third") })
        {
            var result = Run($"dry-run --project \"{project}\" some-proposal");
            Assert.DoesNotContain("project tag", result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("could not be recorded", result.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RunningAProjectVerbRecordsTheProjectInKnownProjects()
    {
        var result = Run($"new --project \"{_fwDataPath}\" --draft d");
        Assert.Equal(0, result.ExitCode);

        using var machine = MachineDatabase.Open(_workerRoot);
        var recorded = Assert.Single(new KnownProjectRegistry(machine).List());
        Assert.Equal(_fwDataPath, recorded.FullFwDataPath, ignoreCase: true);
    }

    [Fact]
    public void RunningTheSameProjectTwiceUpdatesLastSeenRatherThanDuplicating()
    {
        Assert.Equal(0, Run($"new --project \"{_fwDataPath}\" --draft d").ExitCode);
        Assert.Equal(0, Run($"proposals --project \"{_fwDataPath}\"").ExitCode);

        using var machine = MachineDatabase.Open(_workerRoot);
        Assert.Single(new KnownProjectRegistry(machine).List());
    }

    private (int ExitCode, string Output, string Error) Run(string arguments, string? lane = null)
    {
        var start = CliProcess.NewStart();
        start.Arguments = arguments;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        if (lane is not null) start.Environment[MotifSettings.Lane] = lane;

        var run = CliInProcess.RunStart(start);
        return (run.ExitCode, run.Output, run.Error);
    }
}
