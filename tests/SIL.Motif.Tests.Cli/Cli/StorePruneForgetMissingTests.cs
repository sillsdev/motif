using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class StorePruneForgetMissingTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-forget-missing-");
    private readonly string _workerRoot = MachineScope.UniqueScratch("motif-forget-missing-machine-");
    private readonly string _project;
    private readonly string _gone;
    private readonly string _alsoGone;

    public StorePruneForgetMissingTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_workerRoot);
        WorkspaceOwnership.Bootstrap(_root);
        _project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(_project, "synthetic project locator");
        var created = ProjectStoreCommand.Run<string>(_project, MotifProductVersion.CurrentText,
            (_, _) => CommandOutcome<string>.Success("created"));
        Assert.True(created.Succeeded, created.Refusal?.Message);
        _gone = Path.Combine(_root, "unmounted-a", "a.fwdata");
        _alsoGone = Path.Combine(_root, "unmounted-b", "b.fwdata");
        using var machine = MachineDatabase.Open(_workerRoot);
        var registry = new KnownProjectRegistry(machine);
        registry.Record("a", _gone, DateTimeOffset.UtcNow.AddDays(-2));
        registry.Record("b", _alsoGone, DateTimeOffset.UtcNow.AddDays(-2));
    }

    private JsonElement Run(params string[] arguments)
    {
        var start = CliProcess.NewStart();
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        var result = CliInProcess.Run(start, ["store", "prune", "--project", _project, .. arguments, "--json"]);
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Output) ? result.Error : result.Output);
        return document.RootElement.Clone();
    }

    private static Dictionary<string, bool> Forgotten(JsonElement plan) => (plan.TryGetProperty("missingProjects", out var listed)
            ? listed : throw new InvalidOperationException(plan.GetRawText())).EnumerateArray()
        .ToDictionary(item => item.GetProperty("path").GetString()!, item => item.GetProperty("forgotten").GetBoolean());

    [Fact]
    public void ANamedPathForgetsOnlyThatProjectAndTheOtherStaysProtecting()
    {
        var forgotten = Forgotten(Run("--forget-missing", _gone));

        Assert.True(forgotten[Path.GetFullPath(_gone)]);
        Assert.False(forgotten[Path.GetFullPath(_alsoGone)]);
    }

    [Theory]
    [InlineData("all")]
    [InlineData(null)]
    public void AllOrTheBareFlagForgetsEveryMissingProject(string? value)
    {
        var plan = value is null ? Run("--forget-missing") : Run("--forget-missing", value);

        Assert.All(Forgotten(plan).Values, Assert.True);
        Assert.Equal(2, Forgotten(plan).Count);
    }

    [Fact]
    public void APathThatIsNotAMissingKnownProjectIsRefusedByCode()
    {
        var refusal = Run("--forget-missing", Path.Combine(_root, "unmounted-a", "typo.fwdata"));

        Assert.Contains("store.prune-forget-unknown", refusal.GetRawText());
    }

    [Fact]
    public void AutonomousModeAppliesAStorePrunePlanWithoutRequiringMessage()
    {
        var planStart = CliProcess.NewStart();
        planStart.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        planStart.Environment["MOTIF_AUTONOMOUS"] = "1";
        var planResult = CliInProcess.Run(planStart, ["store", "prune", "--project", _project, "--json"]);
        Assert.Equal(0, planResult.ExitCode);
        using var planDoc = JsonDocument.Parse(planResult.Output);
        var planId = planDoc.RootElement.GetProperty("planId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(planId));

        var applyStart = CliProcess.NewStart();
        applyStart.Environment[MotifSettings.WorkerRoot] = _workerRoot;
        applyStart.Environment["MOTIF_AUTONOMOUS"] = "1";
        var applyResult = CliInProcess.Run(applyStart,
            ["store", "prune", "--project", _project, "--apply", "--plan", planId!, "--json"]);
        Assert.True(applyResult.ExitCode == 0, $"Exit {applyResult.ExitCode}: stdout={applyResult.Output} stderr={applyResult.Error}");
        Assert.DoesNotContain("apply.message-required", applyResult.Error + applyResult.Output, StringComparison.Ordinal);
        using var applyDoc = JsonDocument.Parse(applyResult.Output);
        Assert.True(applyDoc.RootElement.GetProperty("applied").GetBoolean());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_workerRoot, recursive: true); } catch (IOException) { }
    }
}
