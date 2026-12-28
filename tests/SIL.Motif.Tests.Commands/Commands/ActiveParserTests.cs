using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Ids;
using SIL.LCModel.Core.KernelInterfaces;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Which parser a project names after initialization, and the warning when it is not HC.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ActiveParserTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private const string OtherSettings =
        "<ParserParameters>\n  <XAmple><MaxNulls>1</MaxNulls><MaxPrefixes>5</MaxPrefixes></XAmple>\n" +
        "  <HC><NotOnClitics>false</NotOnClitics><GuessRoots>1</GuessRoots></HC>\n</ParserParameters>";
    private const string XAmpleNamed = "<ParserParameters><ActiveParser>XAmple</ActiveParser></ParserParameters>";
    private const string HcNamed = "<ParserParameters><ActiveParser>HC</ActiveParser></ParserParameters>";
    private const string Malformed = "<ParserParameters><HC>";
    private readonly string _root = MachineScope.UniqueScratch("motif-active-parser-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("")]
    [InlineData("<ParserParameters />")]
    public void InitializeNamesHcWhenNoParserIsNamed(string parameters)
    {
        var path = ProjectWith(parameters);

        var outcome = Initialize(path);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("HC", outcome.Value!.ActiveParserSet);
        Assert.Null(outcome.Value.ParserWarning);
        Assert.Equal(HcNamed, Parameters(path));
    }

    [Fact]
    public void InitializeAddsOnlyTheParserElementToOtherSettings()
    {
        var path = ProjectWith(OtherSettings);
        var before = Parameters(path)!;

        var outcome = Initialize(path);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(before.Replace("</ParserParameters>", "<ActiveParser>HC</ActiveParser></ParserParameters>"),
            Parameters(path));
    }

    [Fact]
    public void InitializingAnAlreadyInitializedProjectStillNamesHc()
    {
        var path = ProjectWith("");
        Assert.True(Initialize(path).Succeeded);
        Set(path, OtherSettings);

        var outcome = Initialize(path);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(("initialized", "HC"), (outcome.Value!.Status, outcome.Value.ActiveParserSet));
        Assert.Contains("<ActiveParser>HC</ActiveParser>", Parameters(path));
    }

    [Theory]
    [InlineData(XAmpleNamed, "compose-set-active-parser")]
    [InlineData(Malformed, "Fix it in FieldWorks")]
    public void InitializeLeavesANamedOrUnreadableParserAloneAndWarns(string parameters, string repair)
    {
        var path = ProjectWith(parameters);

        var first = Initialize(path);
        var again = Initialize(path);

        foreach (var outcome in new[] { first, again })
        {
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            Assert.Null(outcome.Value!.ActiveParserSet);
            Assert.Contains(repair, outcome.Value.ParserWarning);
        }
        Assert.Equal("already-initialized", again.Value!.Status);
        Assert.Equal(parameters, Parameters(path));
    }

    [Theory]
    [InlineData(HcNamed, null)]
    [InlineData("", "active parser is XAmple, not HC")]
    [InlineData(XAmpleNamed, "active parser is XAmple, not HC")]
    [InlineData(Malformed, "cannot be read as XML")]
    public void CheckAndTrialWarnOnlyWhenTheParserIsNotHc(string parameters, string? expected)
    {
        var path = ProjectWith(parameters);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        var draft = ProposalCommands.New(new(path, Version, "parser", "Nothing"), TestActors.Person);
        Assert.True(draft.Succeeded, draft.Refusal?.Message);
        var parser = FakeParser.CopyRecordingInvocations(Path.Combine(_root, "parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new object[] { new { word = "sag", outcome = "screened" } } });
        using var queue = new MachinePanGlossQueue(["MotifActiveParserTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(parser, queue);

        var check = CheckCommand.Run(new CheckRequest(path, "parser", ["sag"]), "pangloss", CancellationToken.None,
            invoker);
        var trial = TrialWorkflow.Enqueue(
            new EnqueueTrialRequest(path, Version, draft.Value!.ProposalId, Words: ["sag"]),
            _root, parser, BaselineMode.BestEffort,
            CancellationToken.None);

        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        if (expected is null)
        {
            Assert.Null(trial.Value!.ParserWarning);
            Assert.DoesNotContain(check.Value?.ParserWarnings ?? [], line => line.Contains("active parser"));
        }
        else
        {
            Assert.Contains(expected, trial.Value!.ParserWarning);
            Assert.DoesNotContain('\n', trial.Value.ParserWarning!);
            Assert.True(check.Succeeded, check.Refusal?.Message);
            Assert.Equal(trial.Value.ParserWarning, check.Value!.ParserWarnings[0]);
        }
    }

    [Fact]
    public void NamingHcChangesTheBaselineDigest()
    {
        var path = ProjectWith("");
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        var before = BaselineSemanticDigest.Compute(cache);
        var morphology = cache.LangProject.MorphologicalDataOA;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            morphology.ParserParameters = ActiveParserParameters.Write(morphology.ParserParameters, "HC"));

        Assert.NotEqual(before, BaselineSemanticDigest.Compute(cache));
    }

    [Theory]
    [InlineData("HC", false, true)]
    [InlineData("XAmple", false, false)]
    [InlineData("HC", true, false)]
    public void OnlySettingHcAloneNeedsNoTrialAndGuideCoversOnlyTheParserSetting(string parser, bool withGrammar,
        bool noTrial)
    {
        var operations = new List<OperationEnvelope> { SetParser(parser) };
        if (withGrammar)
            operations.Add(new(CanonicalId.Mint(), "grammar/phSegmentRule/delete", target: CanonicalId.Mint()));
        var record = new BlackRecordView(BlackRecords.NotApplicable, null, null, [], BlackRecords.Guide, "r", null);
        var draft = new DraftDocument
        {
            ProposalId = CanonicalId.Mint().Value,
            Operations = [.. operations.Select(operation => new DraftOperation
            {
                OperationId = operation.OperationId.Value, Kind = operation.Kind, Target = operation.Target?.Value,
            })],
        };

        Assert.Equal(noTrial, ActiveParserOnlyProposal.Matches(operations));
        Assert.Equal(!withGrammar, BlackRecords.FirstViolation(record, draft) is null);
    }

    [Theory]
    [InlineData("HC")]
    [InlineData("XAmple")]
    public void OnlyTheSwitchToHcAppliesWithoutATrialOnAProjectWhoseSourceHasNoPath(string parser)
    {
        var toHc = parser == "HC";
        var path = ProjectWith(toHc ? "" : HcNamed);
        AddActiveSourceWithoutPath(path);
        var managed = Path.Combine(_root, "managed");
        Directory.CreateDirectory(managed);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path, NoBackground: true), managed)
            .Succeeded);
        var created = ProposalCommands.New(new(path, Version, "use-hc", "Use HermitCrab"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var id = created.Value!.ProposalId;
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "use-hc", "compose-set-active-parser",
            "{\"activeParser\":\"" + parser + "\"}"), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var black = ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(path, Version, "use-hc",
            NotApplicable: "guide", Reason: "Only selects the parser"), TestActors.Person);
        Assert.True(black.Succeeded, black.Refusal?.Message);
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(path, Version, id, "Why.")).Succeeded);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, Version, "use-hc"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        var dryRun = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(path, Version, id, NoBackground: true));
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        using var runner = new RunnerScope(managed);
        runner.Launcher.Start(path);
        var waited = JobCommands.WaitForDryRun(new WaitForDryRunRequest(path, Version, id, dryRun.Value!.JobId,
            TimeSpan.FromMinutes(5)), wakeRunner: () => runner.Launcher.Start(path));
        Assert.True(waited.Succeeded, waited.Refusal?.Message);

        // A declared gate, so the refusal is the gate's own and not the missing declaration.
        File.WriteAllText(ProjectConfigurationReader.PathFor(new ProjectLocator(path, Path.GetFileNameWithoutExtension(path))),
            "[gate]\nword-sets = [\"gold\"]\n\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold words\"\n" +
            "role = \"regression\"\nselection = \"Gold words\"\n");
        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, id, null, TestActors.Agent,
            NoBackground: true, NoTrial: !toHc, Attribution: new ApplyAttribution("Name the parser")));

        if (!toHc)
        {
            Assert.Equal(RefusalCodes.ApplyTrialGate, applied.Refusal?.Code);
            Assert.Contains("--no-trial only chooses which Dry Run is applied", applied.Refusal!.Message);
            Assert.Equal(HcNamed, Parameters(path));
            return;
        }
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Contains(ActiveParserOnlyProposal.ExemptionReason, applied.Value!.Receipt!.ResultNote);
        Assert.Contains("<ActiveParser>HC</ActiveParser>", Parameters(path));
    }

    private sealed class RunnerScope(string root) : IDisposable
    {
        public InProcessRunnerLauncher Launcher { get; } = new(IsolatedRunner.Options(root));

        public void Dispose() => Launcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static OperationEnvelope SetParser(string parser) =>
        new(CanonicalId.Mint(), MoMorphDataActiveParserOperationKinds.Set, target: CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { value = parser }));

    private static void AddActiveSourceWithoutPath(string path)
    {
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCacheForWrite(path, lease);
        var operation = new OperationEnvelope(CanonicalId.Mint(), ScriptureSourceOperationKinds.Create,
            entityId: CanonicalId.Mint(), target: CanonicalId.FromGuid(cache.LangProject.Guid),
            after: JsonSerializer.SerializeToElement(new
            {
                id = "WORDS", name = "Published words", versification = "English", context = "", kind = "corpus", path = "words.txt",
                listEntity = CanonicalId.Mint().Value,
            }));
        // A published project keeps its Sources with their local paths cleared, so the path is emptied afterwards.
        var clear = new OperationEnvelope(CanonicalId.Mint(), ScriptureSourceOperationKinds.SetPath,
            target: operation.EntityId, after: JsonSerializer.SerializeToElement(new { path = "" }));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var step in new[] { operation, clear })
                OperationHandlerRegistry.Resolve(step.Kind, "test").ApplyAndCaptureEffect(cache, step, []);
        });
        loader.Save(cache);
    }

    private CommandOutcome<ProjectInitializationResponse> Initialize(string path) =>
        ProjectInitializationCommand.Initialize(
            new ProjectInitializationRequest(path, ProjectInitializationCommand.ConfirmationPhrase), _root);

    private string ProjectWith(string parameters)
    {
        var path = pristine.CopyProjectFile();
        Set(path, parameters);
        return path;
    }

    private static void Set(string path, string parameters)
    {
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCacheForWrite(path, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.MorphologicalDataOA.ParserParameters = parameters);
        loader.Save(cache);
    }

    private static string? Parameters(string path)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        return cache.LangProject.MorphologicalDataOA.ParserParameters;
    }
}
