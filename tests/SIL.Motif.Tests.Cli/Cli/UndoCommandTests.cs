using System.Security.Cryptography;
using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class UndoCommandTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-undo-test-");

    public UndoCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    internal static (int ExitCode, string Output, string Error) RunCli(string[] args, IReadOnlyDictionary<string, string?>? env = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = global::SIL.Motif.Cli.Program.Run(
            args,
            output,
            error,
            env ?? new Dictionary<string, string?>(),
            (_, _) => { });
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public void UndoIsReleasedHumanOnlyAndNotExposedAsAgentTool()
    {
        var descriptor = CommandCatalog.Find("undo");
        Assert.NotNull(descriptor);
        Assert.Equal(CommandSurface.Released, descriptor!.Surface);
        Assert.Equal(AgentClass.HumanOnly, descriptor.Agent);
        Assert.False(descriptor.ExposeAsAgentTool);
        Assert.False(descriptor.IsAgentTool);
        Assert.Equal(RefusalCodes.AgentHumanOnly, ProposalCommands.AgentHumanOnlyRefusal(descriptor, TestActors.Agent)?.Code);
        Assert.Null(ProposalCommands.AgentHumanOnlyRefusal(descriptor, TestActors.Person));
    }

    [Fact]
    public void CliDispatchRefusesAutonomousAgentWithAskPersonThreeLineError()
    {
        var fwData = Path.Combine(_root, "AgentUndo.fwdata");
        File.WriteAllText(fwData, "<languageproject />");

        var (exit, output, error) = RunCli(["undo", "--project", fwData, "--autonomous"]);
        Assert.NotEqual(0, exit);
        Assert.Empty(output);
        var lines = error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("error: ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("Why: ", lines[1], StringComparison.Ordinal);
        Assert.Contains("Ask the person", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public void CliDispatchMissingRestorePointRefusesCleanlyWithThreeLineLinguistError()
    {
        var fwData = Path.Combine(_root, "NoUndo.fwdata");
        File.WriteAllText(fwData, "<languageproject />");

        var (exit, output, error) = RunCli(["undo", "--project", fwData]);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), exit);
        Assert.Empty(output);
        var lines = error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("no restore point", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Why: ", lines[1], StringComparison.Ordinal);
        Assert.Contains("store restore", lines[2], StringComparison.Ordinal);
    }

    [Fact]
    public void UndoTextRendererNamesProposalAndNextCommands()
    {
        var response = new UndoResponse(
            "/proj/Koro.fwdata",
            "proposal/ABC123",
            new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 30, 12, 5, 0, TimeSpan.Zero),
            3);

        var rendered = CommandTextRenderer.Render(CommandOutcome<UndoResponse>.Success(response), asJson: false);
        Assert.Equal(0, rendered.ExitCode);
        Assert.Contains("Undid Apply for Proposal proposal/ABC123", rendered.Output, StringComparison.Ordinal);
        Assert.Contains("motif status --project \"/proj/Koro.fwdata\"", rendered.Output, StringComparison.Ordinal);
        Assert.Contains("motif baseline capture --project \"/proj/Koro.fwdata\"", rendered.Output, StringComparison.Ordinal);
    }
}

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class UndoEndToEndTests(PristineProjectFixture pristine) : ApplyPromotionGatingFixtureBase(pristine)
{
    [Fact]
    public void CliUndoRevertsAppliedProposalAndSecondRunRefusesMissing()
    {
        var proposalId = FinalizeAndTrial("cli-undo", "cli undo gloss");
        var before = SHA256.HashData(File.ReadAllBytes(_fwDataPath));
        var intent = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intent, "Correctness", ("alpha", true));

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.NotEqual(before, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.Single(ApplyRestorePoint.ListPoints(_fwDataPath));

        var (exit, output, error) = UndoCommandTests.RunCli(["undo", "--project", _fwDataPath]);
        Assert.Equal(0, exit);
        Assert.Empty(error);
        Assert.Contains($"Undid Apply for Proposal {proposalId}", output, StringComparison.Ordinal);
        Assert.Contains("motif status", output, StringComparison.Ordinal);
        Assert.Contains("motif baseline capture", output, StringComparison.Ordinal);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
        Assert.NotEqual("applied", GetRecord(proposalId).Status);
        Assert.Empty(ApplyRestorePoint.ListPoints(_fwDataPath));

        var (secondExit, _, secondError) = UndoCommandTests.RunCli(["undo", "--project", _fwDataPath]);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), secondExit);
        Assert.Contains("no restore point", secondError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CliUndoRefusesStaleRestorePointWithoutOverwritingLaterEdit()
    {
        var proposalId = FinalizeAndTrial("cli-undo-stale", "cli undo stale gloss");
        var intent = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intent, "Correctness", ("alpha", true));

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        // Simulate a later external edit after Apply.
        File.AppendAllText(_fwDataPath, "<!-- external edit -->");
        var afterEdit = SHA256.HashData(File.ReadAllBytes(_fwDataPath));

        var (exit, output, error) = UndoCommandTests.RunCli(["undo", "--project", _fwDataPath]);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), exit);
        Assert.Empty(output);
        Assert.Contains("changed since the Apply", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Next:", error, StringComparison.Ordinal);
        Assert.Equal(afterEdit, SHA256.HashData(File.ReadAllBytes(_fwDataPath)));
    }
}
