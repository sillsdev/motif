using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The CLI enters the agent scope itself, so an --autonomous call cannot approve through any verb.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class AgentApprovalCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-agent-approval-" + Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot;
    private readonly PristineProjectFixture _pristine;

    public AgentApprovalCliTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private (string Project, SeededText Text) Seeded()
    {
        using var cache = _pristine.NewScratch();
        var text = SeededProject.SeedText(cache, _pristine.Seed);
        var project = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        var captured = CliInProcess.Run(_workerRoot, null, false, "baseline", "capture", "--project", project, "--json");
        Assert.True(captured.ExitCode == 0, captured.FailureDetails);
        return (project, text);
    }

    [Theory]
    [InlineData("leading-flag")]
    [InlineData("trailing-flag")]
    [InlineData("env")]
    [InlineData("person")]
    public void TheTypedDecisionVerbIsRefusedToAnAutonomousCaller(string mode)
    {
        var (project, text) = Seeded();
        var draft = "cli-" + mode;
        Assert.True(CliInProcess.Run(_workerRoot, null, false, "new", "--project", project, "--draft", draft, "--json").ExitCode == 0);
        var intent = JsonSerializer.Serialize(new { decision = "disapprove", analysis = CanonicalId.FromGuid(text.ApprovedAnalysisId).Value });
        var start = CliProcess.CreateStartInfo(_workerRoot, null, false);
        if (mode == "env") start.Environment["MOTIF_AUTONOMOUS"] = "1";
        var args = new List<string>();
        if (mode == "leading-flag") args.Add("--autonomous");
        args.AddRange(["compose-edit-analysis-decision", "--project", project, "--draft", draft, "--intent", intent, "--json"]);
        if (mode == "trailing-flag") args.Add("--autonomous");

        var result = CliInProcess.Run(start, [.. args]);

        if (mode == "person") Assert.Equal(0, result.ExitCode);
        else Assert.Contains("compose.approve-person-only", result.Output + result.Error);
    }

    [Theory]
    [InlineData(AnalysisChangeKinds.Approve, true)]
    [InlineData(AnalysisChangeKinds.Reject, true)]
    [InlineData(AnalysisChangeKinds.Approve, false)]
    public void PutPendingChangeIsRefusedToAnAutonomousCallerWithDeveloperCommandsOn(string kind, bool autonomous)
    {
        var (project, text) = Seeded();
        var pending = CliInProcess.Run(_workerRoot, null, true, "pending-changes", "--project", project, "--json");
        Assert.True(pending.ExitCode == 0, pending.FailureDetails);
        var revision = JsonDocument.Parse(pending.Output).RootElement.GetProperty("revision").GetString()!;
        var start = CliProcess.CreateStartInfo(_workerRoot, null, true);
        if (autonomous) start.Environment["MOTIF_AUTONOMOUS"] = "1";

        var put = CliInProcess.Run(start, "put-pending-change", "--project", project,
            "--expected-revision", revision, "--change-id", "cli-" + kind, "--kind", kind,
            "--word", SeededProject.AnalysedWordForm,
            "--wordform-id", CanonicalId.FromGuid(text.AnalysedWordformId).Value,
            "--stored-analysis-id", CanonicalId.FromGuid(text.ApprovedAnalysisId).Value, "--json");

        if (autonomous) Assert.Contains("compose.approve-person-only", put.Output + put.Error);
        else Assert.True(put.ExitCode == 0, put.Output + put.Error);
    }
}
