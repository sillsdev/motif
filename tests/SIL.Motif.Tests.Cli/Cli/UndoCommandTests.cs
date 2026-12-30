using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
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
    public void MissingRestorePointRefusesCleanlyWithThreeLineLinguistError()
    {
        var fwData = Path.Combine(_root, "NoUndo.fwdata");
        File.WriteAllText(fwData, "<languageproject />");

        var outcome = UndoCommand.Undo(new UndoRequest(fwData));
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.StoreRestorePointMissing, outcome.Refusal!.Code);

        var rendered = CommandTextRenderer.Render(outcome, asJson: false);
        var lines = rendered.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("no restore point", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Why: ", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("Next: ", lines[2], StringComparison.Ordinal);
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
