using SIL.Motif.Host;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary><c>forms transduce --write</c> stages a grammar change, so an agent cites a Guide section with <c>--guide</c> there.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class FormsTransduceGuideTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-transduce-guide-tests", Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly string _vern;

    public FormsTransduceGuideTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        using var scratch = pristine.NewScratch();
        _project = scratch.ProjectId.Path;
        _vern = scratch.WritingSystemFactory.GetStrFromWs(scratch.DefaultVernWs);
        SeededGdrs.Seed(scratch);
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
        {
            scratch.ServiceLocator.WritingSystemManager.GetOrSet("ta", out var tamil);
            scratch.ServiceLocator.WritingSystems.VernacularWritingSystems.Add(tamil);
            scratch.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Add(tamil);
        });
        new FwDataProjectLoader().SavePrivate(scratch);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private (int ExitCode, string Output, string Error) Transduce(string draft, bool agent, params string[] extra)
    {
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "worker"), null, developerCommands: true);
        if (agent) start.Environment[CommandSurfacePolicy.AutonomousEnvironmentVariable] = "1";
        return CliInProcess.Run(start, ["forms", "transduce", "--project", _project, "--from", _vern, "--to", "ta",
            "--converter", "Any-Latin", "--write", "--draft", draft, .. extra, "--json"]);
    }

    private string NewDraft(string name, Actor actor)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project, "1.0", name, null), actor).Succeeded);
        return name;
    }

    [Fact]
    public void AnAgentWithoutAGuideIsRefusedAndTheRefusalNamesAFlagTheVerbAccepts()
    {
        var result = Transduce(NewDraft("t-refused", TestActors.Agent), agent: true);
        Assert.NotEqual(0, result.ExitCode);
        Assert.True((result.Output + result.Error).Contains(RefusalCodes.GuideCiteRequired, StringComparison.Ordinal), result.Output + result.Error);
        Assert.Contains("--guide", result.Output + result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentWithAGuideIsNotRefusedForCitation()
    {
        var result = Transduce(NewDraft("t-cited", TestActors.Agent), agent: true, "--guide", "GDR-1");
        Assert.DoesNotContain(RefusalCodes.GuideCiteRequired, result.Output + result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void APersonMayPassAGuideToo()
    {
        var result = Transduce(NewDraft("t-person", TestActors.Person), agent: false, "--guide", "GDR-1");
        Assert.DoesNotContain("Usage", result.Error, StringComparison.Ordinal);
    }
}
