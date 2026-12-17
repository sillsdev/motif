using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Preferences;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Tooling;

/// <summary>Pins <see cref="MotifDataPaths"/> and the unified <see cref="MotifSettings.UserDataHome"/> root.</summary>
public sealed class MotifDataPathsTests
{
    [Fact]
    public void UserDataHomeFollowsPushedSettingAndRoutesAllPerUserFilesUnderSilMotif()
    {
        var customHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-user-home-" + Guid.NewGuid().ToString("N")));
        var expectedRoot = Path.Combine(customHome, "SIL", "Motif");
        var packageBefore = InstallLayout.AgentPackageFolder();

        using var scope = MotifSettings.Push(
            (MotifSettings.UserDataHome, customHome),
            (MotifSettings.WorkerRoot, null));

        Assert.Equal(customHome, UserDataHome.Path);
        Assert.Equal(expectedRoot, MotifDataPaths.DefaultWorkerRoot);
        Assert.Equal(expectedRoot, MotifDataPaths.ResolveWorkerRoot());
        Assert.Equal(Path.Combine(expectedRoot, "default-proposal-checks.json"), MotifDataPaths.DefaultProposalChecks);
        Assert.Equal(Path.Combine(expectedRoot, "default-proposal-checks.json"), FileDefaultProposalChecksStore.DefaultPath);
        Assert.Equal(Path.Combine(expectedRoot, "scripture-local.json"), MotifDataPaths.ScriptureLocal);
        Assert.Equal(Path.Combine(expectedRoot, "installation-id"), MotifDataPaths.InstallationId);
        Assert.Equal(Path.Combine(expectedRoot, "cache", "realizes-parse-index"), MotifDataPaths.RealizesParseIndexCache);
        Assert.Equal(Path.Combine(expectedRoot, "cache", "sldr"), MotifDataPaths.SldrCache);
        Assert.Equal(Path.Combine(expectedRoot, "cache", "sldr"), MotifDataPaths.TrySldrCache());
        Assert.Equal(Path.Combine(expectedRoot, "tunnel-processes"), MotifDataPaths.TunnelProcesses);
        Assert.Equal(packageBefore, InstallLayout.AgentPackageFolder());
    }

    [Fact]
    public void WorkerRootOverridesDefaultWorkerRootWithoutMovingPerUserFiles()
    {
        var customHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-home-" + Guid.NewGuid().ToString("N")));
        var customWorker = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-worker-" + Guid.NewGuid().ToString("N")));

        using var scope = MotifSettings.Push(
            (MotifSettings.UserDataHome, customHome),
            (MotifSettings.WorkerRoot, customWorker));

        Assert.Equal(Path.Combine(customHome, "SIL", "Motif"), MotifDataPaths.DefaultWorkerRoot);
        Assert.Equal(customWorker, MotifDataPaths.ResolveWorkerRoot());
        Assert.Equal(Path.Combine(customHome, "SIL", "Motif", "default-proposal-checks.json"), MotifDataPaths.DefaultProposalChecks);
    }

    [RequiresNonWindowsFact]
    public void UserDataHomeWinsOverXdgDataHome()
    {
        var customHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-home-" + Guid.NewGuid().ToString("N")));
        var xdgHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-xdg-" + Guid.NewGuid().ToString("N")));

        using var scope = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.UserDataHome] = customHome,
            ["XDG_DATA_HOME"] = xdgHome,
        });

        Assert.Equal(customHome, UserDataHome.Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TrySldrCacheIsNullWhenUserDataHomeSettingIsUnsetOrWhitespace(string? configured)
    {
        var xdgHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-xdg-" + Guid.NewGuid().ToString("N")));

        using var scope = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.UserDataHome] = configured,
            ["XDG_DATA_HOME"] = xdgHome,
        });

        Assert.Null(MotifDataPaths.TrySldrCache());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void UnsetOrWhitespaceUserDataHomeFallsBackToPlatformOrXdg(string? configured)
    {
        var xdgHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "motif-xdg-" + Guid.NewGuid().ToString("N")));

        using var scope = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [MotifSettings.UserDataHome] = configured,
            ["XDG_DATA_HOME"] = xdgHome,
        });

        var expected = HostPlatform.IsWindows
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : xdgHome;
        Assert.Equal(expected, UserDataHome.Path);
    }

    [Fact]
    public void WorkerRootFamiliesAndSidecarsMatchExpectedLayout()
    {
        var workerRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "w"));
        Assert.Equal(Path.Combine(workerRoot, "assessment-runs"), MotifDataPaths.AssessmentRuns(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "assessment-sources"), MotifDataPaths.AssessmentSources(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "baselines"), MotifDataPaths.Baselines(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "captures"), MotifDataPaths.Captures(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "after-grammars"), MotifDataPaths.AfterGrammars(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "pangloss"), MotifDataPaths.PanGloss(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "pangloss", "work"), MotifDataPaths.PanGlossWork(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "pangloss", "markers"), MotifDataPaths.PanGlossMarkers(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "pangloss-invocations"), MotifDataPaths.PanGlossInvocations(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "pending-release"), MotifDataPaths.PendingRelease(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "missing-projects"), MotifDataPaths.MissingProjects(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "p"), MotifDataPaths.Parsimony(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "calls"), MotifDataPaths.Calls(workerRoot));
        Assert.Equal(Path.Combine(workerRoot, "motif.db"), MotifDataPaths.MachineDatabase(workerRoot));

        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj"));
        var store = Path.Combine(parent, "sample.motif.db");
        Assert.Equal(store + ".trial-exports", MotifDataPaths.TrialExports(store));
        Assert.Equal(store + ".review-readings", MotifDataPaths.ReviewReadings(store));
        Assert.Equal(store + ".review-inputs", MotifDataPaths.ReviewInputs(store));
        Assert.Equal(store + ".review-before", MotifDataPaths.ReviewBefore(store));
        Assert.Equal(store + ".review-evidence", MotifDataPaths.ReviewEvidence(store));
        Assert.Equal(store + ".job-inputs", MotifDataPaths.JobInputs(store));
        Assert.Equal(Path.Combine(parent, "sample.motif-backups"), MotifDataPaths.Backups(parent, "sample"));
        Assert.Equal(Path.Combine(parent, "sample.motif-restore"), MotifDataPaths.RestorePoints(parent, "sample"));
    }
}
