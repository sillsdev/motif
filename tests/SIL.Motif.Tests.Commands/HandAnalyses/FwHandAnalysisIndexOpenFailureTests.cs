using SIL.LCModel;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.HandAnalysis;
using Xunit;

namespace SIL.Motif.Tests.Commands.HandAnalyses;

/// <summary>What the hand-analysis index says when it cannot open a private copy of the project.</summary>
public sealed class FwHandAnalysisIndexOpenFailureTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "motif-index-" + Guid.NewGuid().ToString("N"));
    private readonly string _live;

    public FwHandAnalysisIndexOpenFailureTests()
    {
        Directory.CreateDirectory(_folder);
        _live = Path.Combine(_folder, "project.fwdata");
        File.WriteAllText(_live, "<project/>");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed class Sources(string live) : IHandAnalysisProjectSources
    {
        public string? LiveFwData(Guid projectId) => live;
        public string? BaselineFwData(Guid projectId, BaselineSemanticIdentity identity) => live;
    }

    [Fact]
    public async Task AProjectFileLockedByFieldWorksIsRefusedAsUnreadable()
    {
        var index = new FwHandAnalysisIndex(new Sources(_live), (_, _, _) => throw new LcmFileLockedException("held"));

        var outcome = await index.PinAsync(ProjectId, null, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.ProjectUnreadable, outcome.Refusal?.Code);
    }

    [Fact]
    public async Task ABaselineCopyLockedByAnotherProcessIsRefusedAsUnreadableToo()
    {
        var index = new FwHandAnalysisIndex(new Sources(_live), (_, _, _) => throw new LcmFileLockedException("held"));

        var outcome = await index.PinAtBaselineAsync(ProjectId, new("project", "sha256:" + new string('1', 64), "projection"),
            CancellationToken.None);

        Assert.Equal(RefusalCodes.ProjectUnreadable, outcome.Refusal?.Code);
    }
}
