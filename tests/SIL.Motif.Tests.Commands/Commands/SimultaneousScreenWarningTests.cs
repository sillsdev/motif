using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Warns (without refusing) when a simultaneous rewrite rule has an overlapping multi-token focus that will
/// cause PanGloss's Affected Set screen to refuse the grammar (<c>construct.overlapping-simultaneous-multi-token-focus</c>).
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SimultaneousScreenWarningTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _managedRoot = MachineScope.UniqueScratch("motif-simultaneous-screen-warning-");

    public void Dispose()
    {
        try { Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeGrammarHealthInvoker : IPanGlossInvoker
    {
        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label, CancellationToken cancellationToken,
            TimeSpan? wallClockCap = null) =>
            Task.FromResult<PanGlossOutcome>(new PanGlossOutcome.Completed(
                GrammarHealthReports.With(), string.Empty, TimeSpan.Zero));
    }

    private (string Path, string A, string B, string I, string U) NewFeaturedProject()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        static CanonicalId IdOf(IReadOnlyList<OperationEnvelope> ops, string kind) =>
            ops.Single(op => op.Kind == kind).EntityId!.Value;
        static void Apply(LcmCache c, IReadOnlyList<OperationEnvelope> ops)
        {
            NonUndoableUnitOfWorkHelper.Do(c.ActionHandlerAccessor, () =>
            {
                foreach (var op in ops)
                    OperationHandlerRegistry.Resolve(op.Kind, "simultaneous screen warning fixture").ApplyAndCaptureEffect(c, op, []);
            });
        }

        var featOps = AuthorPhonologicalFeatureComposer.Build(cache, new("place",
            [new("front", "fr"), new("back", "bk")]));
        Apply(cache, featOps);
        var placeId = IdOf(featOps, FsFeatureSystemFeaturesOperationKinds.Create);
        var place = cache.ServiceLocator.GetInstance<IFsClosedFeatureRepository>().GetObject(placeId.ToGuid());
        var frontId = CanonicalId.FromGuid(place.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "front").Guid);
        var backId = CanonicalId.FromGuid(place.ValuesOC.First(v => v.Name.BestAnalysisAlternative.Text == "back").Guid);

        var aOps = AuthorPhonemeComposer.Build(cache, new("a", ["a"], [new(placeId, frontId)]));
        Apply(cache, aOps);
        var bOps = AuthorPhonemeComposer.Build(cache, new("b", ["b"], [new(placeId, backId)]));
        Apply(cache, bOps);
        var iOps = AuthorPhonemeComposer.Build(cache, new("i", ["i"], [new(placeId, frontId)]));
        Apply(cache, iOps);
        var uOps = AuthorPhonemeComposer.Build(cache, new("u", ["u"], [new(placeId, backId)]));
        Apply(cache, uOps);

        new FwDataProjectLoader().Save(cache);
        return (
            path,
            IdOf(aOps, PhPhonemeSetPhonemesOperationKinds.Create).Value,
            IdOf(bOps, PhPhonemeSetPhonemesOperationKinds.Create).Value,
            IdOf(iOps, PhPhonemeSetPhonemesOperationKinds.Create).Value,
            IdOf(uOps, PhPhonemeSetPhonemesOperationKinds.Create).Value);
    }

    private static string RuleJson(string name, string direction, string[] input, string[] output) => JsonSerializer.Serialize(new
    {
        name,
        direction,
        input = input.Select(id => new { phoneme = id }).ToArray(),
        output = output.Select(id => new { phoneme = id }).ToArray(),
        left = Array.Empty<object>(),
        right = Array.Empty<object>(),
    });

    [Fact]
    public void AuthorSimultaneousOverlappingMultiTokenRuleSucceedsAndWarns()
    {
        var (path, a, b, _, _) = NewFeaturedProject();
        Assert.True(ProposalCommands.New(new(path, Version, "gem", "Geminate"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(path, Version, "same-len", "Same length"), TestActors.Person).Succeeded);

        var outcome = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "gem", "compose-author-phonological-rule", RuleJson("geminate a", "simultaneous", [a, a], [b])), TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var advisory = Assert.Single(outcome.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus, advisory.Code);
        Assert.Contains("simultaneous", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("screen", advisory.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("construct.overlapping-simultaneous-multi-token-focus", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("left-to-right", advisory.Message, StringComparison.Ordinal);

        var rendered = CommandTextRenderer.Render(outcome, asJson: false).Output;
        Assert.Contains("Advisory " + ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus, rendered, StringComparison.Ordinal);

        // Same-length simple-node simultaneous overlapping rules are admitted in PanGloss v0.47.0 (#1489).
        var sameLen = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "same-len", "compose-author-phonological-rule", RuleJson("same-len geminate", "simultaneous", [a, a], [b, b])), TestActors.Person);
        Assert.True(sameLen.Succeeded, sameLen.Refusal?.Message);
        Assert.Null(sameLen.Value!.Advisories);
    }

    [Fact]
    public void AuthorLeftToRightSingleTokenAndNonOverlappingSimultaneousRulesEmitNoWarning()
    {
        var (path, a, b, i, u) = NewFeaturedProject();
        Assert.True(ProposalCommands.New(new(path, Version, "ltr", "LTR"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(path, Version, "one", "Single"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.New(new(path, Version, "disjoint", "Disjoint"), TestActors.Person).Succeeded);

        var ltr = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "ltr", "compose-author-phonological-rule", RuleJson("geminate ltr", "left-to-right", [a, a], [b, b])), TestActors.Person);
        var single = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "one", "compose-author-phonological-rule", RuleJson("single sim", "simultaneous", [a], [b])), TestActors.Person);
        var disjoint = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, "disjoint", "compose-author-phonological-rule", RuleJson("iu sim", "simultaneous", [i, u], [u, i])), TestActors.Person);

        Assert.True(ltr.Succeeded, ltr.Refusal?.Message);
        Assert.True(single.Succeeded, single.Refusal?.Message);
        Assert.True(disjoint.Succeeded, disjoint.Refusal?.Message);
        Assert.Null(ltr.Value!.Advisories);
        Assert.Null(single.Value!.Advisories);
        Assert.Null(disjoint.Value!.Advisories);
    }

    [Fact]
    public void EditPhonologicalRuleWarnsWhenResultingRuleBecomesOverlappingSimultaneousAndClearsWhenFixed()
    {
        var (path, a, b, i, u) = NewFeaturedProject();
        string ltrRuleId = "", singleRuleId = "", simRuleId = "";
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, lease))
        {
            static CanonicalId SeedRule(LcmCache c, AuthorPhonologicalRuleIntent intent)
            {
                var ops = AuthorPhonologicalRuleComposer.Build(c, intent);
                NonUndoableUnitOfWorkHelper.Do(c.ActionHandlerAccessor, () =>
                {
                    foreach (var op in ops)
                        OperationHandlerRegistry.Resolve(op.Kind, "edit rule warning fixture").ApplyAndCaptureEffect(c, op, []);
                });
                return ops.Single(op => op.Kind == PhPhonDataPhonRulesOperationKinds.Create).EntityId!.Value;
            }

            var pa = CanonicalId.Parse(a);
            var pb = CanonicalId.Parse(b);
            var ltrId = SeedRule(cache, new("ltr rule", PhonologicalRuleDirection.LeftToRightIterative,
                [new(Phoneme: pa), new(Phoneme: pa)], [new(Phoneme: pb)], [], []));
            ltrRuleId = ltrId.Value;
            var singleId = SeedRule(cache, new("single sim", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: pa)], [new(Phoneme: pb)], [], [],
                Placement: new Placement(ltrId, null)));
            singleRuleId = singleId.Value;
            simRuleId = SeedRule(cache, new("sim rule", PhonologicalRuleDirection.Simultaneous,
                [new(Phoneme: pa), new(Phoneme: pa)], [new(Phoneme: pb)], [], [],
                Placement: new Placement(singleId, null))).Value;
            loader.Save(cache);
        }

        // 1. left-to-right [a, a] -> [b] edit direction to simultaneous => warns.
        Assert.True(ProposalCommands.New(new(path, Version, "edit-dir", "Edit direction"), TestActors.Person).Succeeded);
        var toSim = ProposalCommands.ComposeIntent(new(path, Version, "edit-dir", "compose-edit-phonological-rule",
            JsonSerializer.Serialize(new { rule = ltrRuleId, direction = "simultaneous" })), TestActors.Person);
        Assert.True(toSim.Succeeded, toSim.Refusal?.Message);
        var dirAdvisory = Assert.Single(toSim.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus, dirAdvisory.Code);

        // 2. simultaneous [a] -> edit input to [a, a] (length-changing -> [b]) => warns.
        Assert.True(ProposalCommands.New(new(path, Version, "edit-input", "Edit input"), TestActors.Person).Succeeded);
        var toGem = ProposalCommands.ComposeIntent(new(path, Version, "edit-input", "compose-edit-phonological-rule",
            JsonSerializer.Serialize(new
            {
                rule = singleRuleId,
                input = new[] { new { phoneme = a }, new { phoneme = a } },
                output = new[] { new { phoneme = b } },
            })), TestActors.Person);
        Assert.True(toGem.Succeeded, toGem.Refusal?.Message);
        var inputAdvisory = Assert.Single(toGem.Value!.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus, inputAdvisory.Code);

        // 3. Also via compose-batch: editing direction on ltrRuleId to simultaneous propagates the advisory.
        Assert.True(ProposalCommands.New(new(path, Version, "edit-batch", "Edit in batch"), TestActors.Person).Succeeded);
        var batchEditJson = JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-edit-phonological-rule",
                    intent = new { rule = ltrRuleId, direction = "simultaneous" },
                },
            },
        });
        var batchEdit = ProposalCommands.ComposeBatch(new(path, Version, "edit-batch", batchEditJson), TestActors.Person);
        Assert.True(batchEdit.Succeeded, batchEdit.Refusal?.Message);
        var batchEditAdvisory = Assert.Single(batchEdit.Value!.Advisories!,
            item => item.Code == ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus);
        Assert.Equal([0], batchEditAdvisory.Intents);

        // 4. simultaneous [a, a] -> edit direction to left-to-right OR input to disjoint [i, u] => clears warning.
        Assert.True(ProposalCommands.New(new(path, Version, "fix-dir", "Fix direction"), TestActors.Person).Succeeded);
        var toLtr = ProposalCommands.ComposeIntent(new(path, Version, "fix-dir", "compose-edit-phonological-rule",
            JsonSerializer.Serialize(new { rule = simRuleId, direction = "left-to-right" })), TestActors.Person);
        Assert.True(toLtr.Succeeded, toLtr.Refusal?.Message);
        Assert.Null(toLtr.Value!.Advisories);

        Assert.True(ProposalCommands.New(new(path, Version, "fix-input", "Fix input"), TestActors.Person).Succeeded);
        var toDisjoint = ProposalCommands.ComposeIntent(new(path, Version, "fix-input", "compose-edit-phonological-rule",
            JsonSerializer.Serialize(new
            {
                rule = simRuleId,
                input = new[] { new { phoneme = i }, new { phoneme = u } },
            })), TestActors.Person);
        Assert.True(toDisjoint.Succeeded, toDisjoint.Refusal?.Message);
        Assert.Null(toDisjoint.Value!.Advisories);
    }

    [Fact]
    public void ComposeBatchPropagatesSimultaneousOverlappingFocusAdvisory()
    {
        var (path, a, b, _, _) = NewFeaturedProject();
        Assert.True(ProposalCommands.New(new(path, Version, "batch", "Batch"), TestActors.Person).Succeeded);
        var batchJson = JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-author-phonological-rule",
                    intent = new
                    {
                        name = "batch geminate",
                        direction = "simultaneous",
                        input = new[] { new { phoneme = a }, new { phoneme = a } },
                        output = new[] { new { phoneme = b } },
                        left = Array.Empty<object>(),
                        right = Array.Empty<object>(),
                    },
                },
            },
        });

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "batch", batchJson), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var advisory = Assert.Single(batch.Value!.Advisories!,
            item => item.Code == ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus);
        Assert.Equal([0], advisory.Intents);
        Assert.Contains("left-to-right", advisory.Message, StringComparison.Ordinal);

        var rendered = CommandTextRenderer.Render(batch, asJson: false).Output;
        Assert.Contains("Advisory " + ComposeAdvisoryCodes.OverlappingSimultaneousMultiTokenFocus, rendered, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("simultaneous", true, false, false, true)]
    [InlineData("simultaneous", true, true, false, false)]
    [InlineData("left-to-right", true, false, false, false)]
    [InlineData("simultaneous", true, false, true, false)]
    [InlineData("simultaneous", false, false, false, false)]
    public void GrammarCheckWarnsOnlyForEnabledSimultaneousOverlappingMultiTokenRules(
        string direction, bool overlapping, bool sameLength, bool disabled, bool expectsWarning)
    {
        var (path, a, b, i, u) = NewFeaturedProject();
        var ruleDirection = direction == "simultaneous"
            ? PhonologicalRuleDirection.Simultaneous
            : PhonologicalRuleDirection.LeftToRightIterative;
        var input = overlapping
            ? new[] { new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(a)), new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(a)) }
            : new[] { new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(i)), new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(u)) };
        var output = sameLength
            ? new[] { new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(b)), new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(b)) }
            : new[] { new PhonologicalRuleItem(Phoneme: CanonicalId.Parse(b)) };

        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = loader.LoadCacheForWrite(path, lease))
        {
            var ops = AuthorPhonologicalRuleComposer.Build(cache,
                new("probe rule", ruleDirection, input, output, [], []));
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var op in ops)
                    OperationHandlerRegistry.Resolve(op.Kind, "grammar check simultaneous fixture").ApplyAndCaptureEffect(cache, op, []);
                if (disabled)
                    Assert.Single(cache.LangProject.PhonologicalDataOA.PhonRulesOS).Disabled = true;
            });
            loader.Save(cache);
        }

        Directory.CreateDirectory(_managedRoot);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _managedRoot).Succeeded);
        var checkOutcome = GrammarCheckQuery.Query(new GrammarCheckRequest(path), new FakeGrammarHealthInvoker(), CancellationToken.None);
        Assert.True(checkOutcome.Succeeded, checkOutcome.Refusal?.Message);
        var check = checkOutcome.Value!;

        var findings = check.Findings.Where(f => f.Code == GrammarFindingCodes.OverlappingSimultaneousMultiTokenFocus).ToArray();
        if (!expectsWarning)
        {
            Assert.Empty(findings);
            return;
        }
        var finding = Assert.Single(findings);
        Assert.Equal(GrammarDiagnosticLevel.Warning, finding.Severity);
        Assert.Contains("simultaneous", finding.Description, StringComparison.Ordinal);
        Assert.Contains("construct.overlapping-simultaneous-multi-token-focus", finding.Explanation, StringComparison.Ordinal);
        Assert.Contains("left-to-right", finding.Guidance, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(check.Summary, s => s.Code == GrammarFindingCodes.OverlappingSimultaneousMultiTokenFocus).Count);

        var warnings = WarningsCommand.Warnings(new WarningsRequest(path, Kind: GrammarFindingCodes.OverlappingSimultaneousMultiTokenFocus));
        Assert.True(warnings.Succeeded, warnings.Refusal?.Message);
        Assert.Single(warnings.Value!.Findings);
    }
}
