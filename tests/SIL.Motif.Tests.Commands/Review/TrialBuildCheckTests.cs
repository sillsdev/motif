using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The build check on a Trial: same source and PanGloss pass; a different or unrecorded build is refused.</summary>
public sealed class TrialBuildCheckTests
{
    private const string Sha = "91b28c939000000000000000000000000000000a";
    private const string OtherSha = "ec276897a000000000000000000000000000000b";
    private static readonly TrialBuild Running = new(Sha, "0.4.2", "0.3.6");

    private static Refusal? Check(TrialBuild? recorded, TrialBuild running) =>
        TrialBuildCheck.Refuse(recorded, "/p/swh.fwdata", "proposal/p1", "job/j1", runningBuild: running);

    [Fact]
    public void ATrialOfTheSameBuildIsAccepted() => Assert.Null(Check(Running with { }, Running));

    [Fact]
    public void ARebuildOfTheSameCommitMatchesBecauseOnlyTheSourceShaCounts() =>
        Assert.Null(Check(new TrialBuild(Sha.ToUpperInvariant(), "0.4.2", "0.3.6"), Running));

    [Fact]
    public void ADifferentSourceShaIsRefusedAndTheMessageNamesBothBuildsAndTheCommandToRerun()
    {
        var refusal = Check(Running with { MotifSourceSha = OtherSha }, Running);

        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, refusal?.Code);
        Assert.Contains(OtherSha, refusal!.Message, StringComparison.Ordinal);
        Assert.Contains(Sha, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Run the Trial again on this build: motif trial --project /p/swh.fwdata proposal/p1 --wait", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("job/j1", refusal.Facts!["trialJobId"]);
    }

    [Fact]
    public void ADifferentPanglossVersionIsRefused()
    {
        var refusal = Check(Running with { PanglossVersion = "0.3.5" }, Running);

        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, refusal?.Code);
        Assert.Contains("PanGloss version differs", refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialThatRecordsNoBuildIsRefusedWithTheRerunHint()
    {
        var refusal = Check(null, Running);

        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, refusal?.Code);
        Assert.Contains("records no Motif or PanGloss build", refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("motif trial --project /p/swh.fwdata proposal/p1 --wait", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoUnstampedBuildsMatchOnlyWhenTheirCompiledAssembliesDo()
    {
        var dev = Running with { MotifSourceSha = null, UnstampedBuildId = "aaaa" };

        Assert.Null(Check(dev with { }, dev));
        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, Check(dev with { UnstampedBuildId = "bbbb" }, dev)?.Code);
        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, Check(dev with { UnstampedBuildId = null }, dev)?.Code);
        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers,
            Check(dev with { UnstampedBuildId = null }, dev with { UnstampedBuildId = null })?.Code);
    }

    [Fact]
    public void AStampedAndAnUnstampedBuildNeverMatchEitherWayRound()
    {
        var dev = Running with { MotifSourceSha = null, UnstampedBuildId = "aaaa" };

        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, Check(Running, dev)?.Code);
        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, Check(dev, Running)?.Code);
    }

    [Fact]
    public void APanglossVersionNobodyCouldReadMatchesNothing()
    {
        var unread = Running with { PanglossVersion = null };

        Assert.Equal(RefusalCodes.ApplyTrialBuildDiffers, Check(unread, unread)?.Code);
    }

    [Fact]
    public void AnUnstampedRunningBuildNamesItsAssembliesAndAStampedOneDoesNot()
    {
        var dev = TrialBuildIdentity.Describe(null, "0.3.6");

        Assert.Equal(16, dev.UnstampedBuildId?.Length);
        Assert.Equal(dev.UnstampedBuildId, TrialBuildIdentity.Describe(null, "0.3.6").UnstampedBuildId);
        Assert.Null(TrialBuildIdentity.Describe(Sha, "0.3.6").UnstampedBuildId);
    }

    [Fact]
    public void ARebuiltCommandsAssemblyChangesTheUnstampedIdThoughTheRunnerDoesNotLoadIt()
    {
        var copy = Directory.CreateTempSubdirectory("motif-build-id-").FullName;
        try
        {
            foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "SIL.Motif.*.dll"))
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            var before = TrialBuildIdentity.Identify(copy);
            Assert.Equal(TrialBuildIdentity.Describe(null, "0.3.6").UnstampedBuildId, before);

            // Another assembly's bytes under its name carry another module id, as a rebuild would.
            File.Copy(Path.Combine(copy, "SIL.Motif.Help.dll"), Path.Combine(copy, "SIL.Motif.Commands.dll"), overwrite: true);

            Assert.NotEqual(before, TrialBuildIdentity.Identify(copy));
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }
}
