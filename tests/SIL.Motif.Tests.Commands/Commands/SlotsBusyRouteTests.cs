using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Every route that reads a parser outcome answers a busy parser with the slots-busy refusal.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class SlotsBusyRouteTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Told = "The slots stayed busy.";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.SlotsBusyRouteTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Check()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, "0.1.0", "busy", "Nothing"), TestActors.Person).Succeeded);

        Busy(CheckCommand.Run(new CheckRequest(path, "busy", ["sag"]), "pangloss", CancellationToken.None,
            Invoker()));
    }

    [Fact]
    public void GrammarCheckAndTryWord()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);

        Busy(GrammarCheckQuery.Query(new GrammarCheckRequest(path), Invoker(), CancellationToken.None));
        Busy(WordTraceQuery.Query(new WordTraceRequest(path, "sagd"), new PanGlossTracer(Invoker()),
            CancellationToken.None));
    }

    [Fact]
    public void RejectionTraceWhyLostAndWhyNot()
    {
        Busy(RejectionTraceQuery.Shape(Outcome(), "p.fwdata", "word", 5, "baseline"));
        Busy(RejectionTraceQuery.Describe(Outcome(), "p.fwdata", "word", 5, "baseline").Result);
        Busy(WhyNotQuery.Shape(Outcome(), "p.fwdata", "word", [], "baseline"));
    }

    [Fact]
    public void GenerateBatch()
    {
        Directory.CreateDirectory(_root);
        var plan = new GenerateBatchQuery.Planned(
            [new GenerateBatchQuery.PlannedLine(1, "a", "00000000-0000-0000-0000-000000000001",
                null, "00000000-0000-0000-0000-000000000002",
                [[new ResolvedMorpheme("00000000-0000-0000-0000-000000000003",
                    "00000000-0000-0000-0000-000000000004", "MoInflAffMsa", "-s")]])], [], false);

        Busy(GenerateBatchQuery.Generate(new GenerateBatchRequest("p", "b", Path.Combine(_root, "out.jsonl")),
            TestActors.Person, Invoker(), "0.35.6", "g.fwdata", "sha256:ab", "baseline", plan, CancellationToken.None));
    }

    [Fact]
    public async Task APhonologyAssessmentProducesNothing()
    {
        var candidate = Directory.CreateDirectory(Path.Combine(_root, "candidate")).FullName;
        File.WriteAllText(Path.Combine(candidate, "project.fwdata"), "fake grammar bytes");
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "worker"))), Invoker());

        var refused = await Assert.ThrowsAsync<AssessorUnavailableException>(() => assessor.ProduceAsync(
            new AssessmentScope.PhonologyExamples(null!,
                [new PhonologyExample("front", "a-ku", ["e-ki"], new PhonologyGenerationContext.HcXmlEntry("entry-17"))],
                PhonologyExampleValidation.DefaultLimits), candidate, CancellationToken.None));

        Assert.Equal(Told, refused.SlotsBusyDetail);
    }

    private static PanGlossOutcome Outcome() => new PanGlossOutcome.Unavailable(Told) { SlotsBusy = true };

    private static FakeInvoker Invoker() => new() { Respond = _ => Outcome() };

    private static void Busy<T>(CommandOutcome<T> outcome) where T : class
    {
        Assert.Equal(RefusalCodes.PanGlossSlotsBusy, outcome.Refusal?.Code);
        Assert.Equal(Told, outcome.Refusal!.Message);
    }
}
