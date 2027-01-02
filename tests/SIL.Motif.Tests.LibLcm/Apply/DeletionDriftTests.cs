using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Apply;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class DeletionDriftTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Digest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    // Kinds whose name says deletion and which delete no object.
    private static readonly Dictionary<string, string> DeletesNothing = new()
    {
        ["analysis/wfiAnalysis/removeAgentEvaluations"] = "takes an agent's opinion off the analysis and deletes no object",
        ["guide/pattern/retire"] = "marks the pattern retired and keeps it",
        [LexicalRelationOperationKinds.RemoveLink] = "removes one target reference from a lexical relation with at least three targets and keeps the lexical relation",
        [VariantLinkOperationKinds.RemoveComponent] = "removes one component reference from a multi-component variant link and keeps the variant reference",
    };

    private sealed record Probe(ILexEntry Entry, ILexEntry Other, IMoMorphSynAnalysis Msa, IFsFeatStruc Features,
        ILexEntryInflType InflType, IFsFeatStruc InflFeats, IText Text);

    private sealed record Case(Func<Probe, ICmObject> Target, Func<Probe, object> After, Func<Probe, ICmObject> Deleted);

    private static Case Named(Func<Probe, object>? after = null) =>
        new(probe => probe.Entry, after ?? (_ => new { }), probe => probe.Entry);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        [AdhocReferenceOperationKinds.Delete] = Named(),
        [AffixProcessDeleteOperationKinds.Delete] = Named(p => new
        {
            entry = Id(p.Other), lexeme = true, replacement = (string?)null, graphDigest = Digest, members = new[] { Id(p.Entry) },
        }),
        [AffixProcessMemberDeleteOperationKinds.DeleteContext] = Named(),
        [AffixProcessMemberDeleteOperationKinds.DeleteInput] = Named(),
        [AffixProcessMemberDeleteOperationKinds.DeleteOutput] = Named(),
        [AffixSlotDeleteOperationKinds.DeleteAffixSlots] = Named(),
        [AffixTemplateDeleteOperationKinds.DeleteAffixTemplates] = Named(),
        [AlternateFormRemoveOperationKinds.Remove] = new(p => p.Other, p => new { form = Id(p.Entry) }, p => p.Entry),
        [AlternateFormRetirementOperationKinds.DeleteAlternateForm] = new(p => p.Other, p => new
        {
            forms = new[] { Id(p.Entry.LexemeFormOA) }, duplicateSurvivors = new[] { Id(p.Other) },
            formWitnesses = new[] { Id(p.Entry.LexemeFormOA), Id(p.Other) }.Select(form => new { form, semanticDigest = Digest }),
            before = new[] { Id(p.Entry.LexemeFormOA) }, after = Array.Empty<string>(),
        }, p => p.Entry.LexemeFormOA),
        [BoundaryMarkerDeleteOperationKinds.DeleteBoundaryMarkers] = Named(),
        [CompoundRuleDeleteOperationKinds.Delete] = Named(),
        [FsFeatStrucFeatureSpecsOperationKinds.DeleteFeatureSpecs] = Named(),
        [LexEntryInflTypeOperationKinds.DeleteInflFeats] = new(p => p.InflType, _ => new { }, p => p.InflFeats),
        [LexEntryLexemeFormOperationKinds.DeleteLexemeForm] = new(p => p.Entry, _ => new { }, p => p.Entry.LexemeFormOA),
        [LexEntryMergeOperationKinds.Merge] = Named(p => new { lexicon = Id(p.Other), into = Id(p.Other) }),
        [LexEntryRemoveOperationKinds.Remove] = Named(p => new { lexicon = Id(p.Other) }),
        [LexicalRelationOperationKinds.Delete] = Named(),
        [LexSenseDeleteOperationKinds.DeleteSense] = Named(_ => new { msa = (string?)null }),
        [LexSenseMergeOperationKinds.Merge] = Named(p => new { owner = Id(p.Other), topLevel = true, into = Id(p.Other), force = false }),
        [LexSenseRemoveOperationKinds.Remove] = Named(p => new { owner = Id(p.Other), topLevel = true, entry = Id(p.Other), msas = Array.Empty<string>() }),
        [MorphoSyntaxAnalysisDeleteOperationKinds.Delete] = Named(),
        [MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures] = new(p => p.Msa, _ => new { }, p => p.Features),
        [PhonemeDeleteOperationKinds.DeleteCodes] = Named(),
        [PhonemeDeleteOperationKinds.DeletePhonemes] = Named(),
        [PhonologicalRuleDeleteOperationKinds.CollectUnusedFeatConstraints] = new(p => p.Other, p => new { constraints = new[] { Id(p.Entry) } }, p => p.Entry),
        [PhonologicalRuleDeleteOperationKinds.DeleteContexts] = Named(),
        [PhonologicalRuleDeleteOperationKinds.DeletePhonRules] = Named(),
        [PhonologicalRuleDeleteOperationKinds.DeleteRightHandSides] = Named(),
        [RetireRedundantZeroAffixOperationKinds.DeleteGraph] = Named(),
        [StemNameDeleteOperationKinds.DeleteRegions] = Named(),
        [StemNameDeleteOperationKinds.DeleteStemNames] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteEnvironment] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteExceptionFeature] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteInflectionClass] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteInflectionFeature] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteNaturalClass] = Named(),
        [UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature] = Named(),
        [UnusedObjectDeleteOperationKinds.DeleteTextSegmentNote] = Named(),
        [VariantLinkOperationKinds.Delete] = Named(),
        [WfiAnalysisOperationKinds.DeleteAnalysis] = Named(),
        [LangProjectTextsDeleteOperationKinds.Delete] = new(p => p.Text, _ => new { }, p => p.Text),
    };

    public static TheoryData<string> DeletingKinds()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(DeletedObjectFootprint).Module.ModuleHandle);
        var named = OperationHandlerRegistry.RegisteredKinds.Where(kind =>
        {
            var verb = kind.Split('/')[^1];
            return verb.StartsWith("delete", StringComparison.Ordinal) || verb.StartsWith("merge", StringComparison.Ordinal) ||
                verb.StartsWith("retire", StringComparison.Ordinal) ||
                verb.StartsWith("remove", StringComparison.Ordinal) && !verb.StartsWith("removeRef", StringComparison.Ordinal);
        });
        var data = new TheoryData<string>();
        foreach (var kind in named.Union(Cases.Keys).Except(DeletesNothing.Keys).Order(StringComparer.Ordinal)) data.Add(kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(DeletingKinds))]
    public void EveryDeletingKindBindsWhatItDeletes(string kind)
    {
        Assert.True(Cases.TryGetValue(kind, out var test),
            $"'{kind}' is new: add a case here, or list it in DeletesNothing with the reason.");
        var probe = Seed();
        var deleted = test!.Deleted(probe);
        var proposal = Proposal(Operation(kind, test.Target(probe), test.After(probe)));

        var before = Bound(proposal, deleted);
        NonUndo(() => Edit(deleted));

        Assert.NotEqual(before, Bound(proposal, deleted));
    }

    [Theory]
    [InlineData("environment")]
    [InlineData("lexemeForm")]
    [InlineData("entry")]
    [InlineData("ruleMember")]
    [InlineData("ruleConstraint")]
    [InlineData("inputMember")]
    [InlineData("entryMember")]
    public void AnEditAfterTheDryRunIsDriftAndTheProjectKeepsIt(string what)
    {
        var (proposal, edited) = Deletion(what);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(edited));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(edited.IsValidObject);
    }

    [Theory]
    [InlineData("environment")]
    [InlineData("lexemeForm")]
    [InlineData("entry")]
    [InlineData("ruleMember")]
    [InlineData("ruleConstraint")]
    [InlineData("inputMember")]
    [InlineData("entryMember")]
    public void AnUnchangedObjectIsStillDeleted(string what)
    {
        var (proposal, deleted) = Deletion(what);
        var id = deleted.Guid;
        var dryRun = ScratchDryRun.Of(_cache, proposal);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
    }

    [Fact]
    public void AReferenceAddedAfterTheDryRunStillLetsAMergeRun()
    {
        var (proposal, merged, survivor) = Merge();
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        IWfiMorphBundle bundle = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>().Create();
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = merged.LexemeFormOA;
        });
        var id = merged.Guid;

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
        Assert.Equal(survivor, bundle.MorphRA.Owner);
    }

    [Fact]
    public void AnEditOfTheMergedEntryAfterTheDryRunIsDrift()
    {
        var (proposal, merged, _) = Merge();
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => merged.LexemeFormOA.IsAbstract = true);

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(merged.IsValidObject);
    }

    [Fact]
    public void AParagraphStyleIsPartOfAnOwnedGraph()
    {
        IStText contents = null!;
        IStTxtPara paragraph = null!;
        NonUndo(() =>
        {
            var text = _cache.ServiceLocator.GetInstance<ITextFactory>().Create();
            contents = _cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            text.ContentsOA = contents;
            paragraph = _cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            contents.ParagraphsOS.Add(paragraph);
        });
        var before = OwnedGraphGuard.Digest(_cache, contents);

        var style = TsStringUtils.MakePropsBldr();
        style.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, "Normal");
        NonUndo(() => paragraph.StyleRules = style.GetTextProps());

        Assert.NotEqual(before, OwnedGraphGuard.Digest(_cache, contents));
    }

    [Fact]
    public void ReplacingALexemeFormRefusesWhenTheOldFormChangedAfterTheDryRun()
    {
        var probe = Seed();
        var oldForm = probe.Entry.LexemeFormOA;
        var ws = _cache.DefaultVernWs;
        var tag = _cache.WritingSystemFactory.GetStrFromWs(ws);
        NonUndo(() => oldForm.Form.set_String(ws, TsStringUtils.MakeString("old", ws)));
        var operation = new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.CreateLexemeForm,
            CanonicalId.Mint(), CanonicalId.FromGuid(probe.Entry.Guid),
            Json(new { morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, ws = tag, text = "new" }));
        var proposal = Proposal(operation);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => oldForm.Form.set_String(ws, TsStringUtils.MakeString("corrected", ws)));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(oldForm.IsValidObject);
        Assert.Equal("corrected", oldForm.Form.get_String(ws).Text);
    }

    [Fact]
    public void ReplacingALexemeFormRefusesWhenAReferenceToTheOldFormWasAddedAfterTheDryRun()
    {
        var probe = Seed();
        var oldForm = probe.Entry.LexemeFormOA;
        var ws = _cache.DefaultVernWs;
        var tag = _cache.WritingSystemFactory.GetStrFromWs(ws);
        NonUndo(() => oldForm.Form.set_String(ws, TsStringUtils.MakeString("old", ws)));
        var operation = new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.CreateLexemeForm,
            CanonicalId.Mint(), CanonicalId.FromGuid(probe.Entry.Guid),
            Json(new { morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, ws = tag, text = "new" }));
        var proposal = Proposal(operation);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>().Create();
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = oldForm;
        });

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(oldForm.IsValidObject);
    }

    [Fact]
    public void ReplacingStemFeaturesRefusesWhenTheOldFeaturesChangedAfterTheDryRun()
    {
        var probe = Seed();
        var oldFeatures = probe.Features;
        var operation = new OperationEnvelope(CanonicalId.Mint(), MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures,
            CanonicalId.Mint(), CanonicalId.FromGuid(probe.Msa.Guid), Json(new { }));
        var proposal = Proposal(operation);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(oldFeatures));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(oldFeatures.IsValidObject);
    }

    [Fact]
    public void ReplacingALexemeFormAllowsAnUnrelatedEditAfterTheDryRun()
    {
        var probe = Seed();
        var ws = _cache.DefaultVernWs;
        var tag = _cache.WritingSystemFactory.GetStrFromWs(ws);
        var newFormId = CanonicalId.Mint();
        var operation = new OperationEnvelope(CanonicalId.Mint(), LexEntryLexemeFormOperationKinds.CreateLexemeForm,
            newFormId, CanonicalId.FromGuid(probe.Entry.Guid),
            Json(new { morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, ws = tag, text = "new" }));
        var proposal = Proposal(operation);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(probe.Other));

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.Equal(newFormId.ToGuid(), probe.Entry.LexemeFormOA.Guid);
    }

    [Fact]
    public void RemovingAParagraphRefusesWhenABackTranslationWasAddedAfterTheDryRun()
    {
        ICmPossibility item = null!;
        IStTxtPara removed = null!, kept = null!;
        var ws = _cache.DefaultAnalWs;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var list = _cache.LangProject.LexDbOA.DomainTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            item = services.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(item);
            var text = services.GetInstance<IStTextFactory>().Create();
            item.DiscussionOA = text;
            removed = services.GetInstance<IStTxtParaFactory>().Create();
            kept = services.GetInstance<IStTxtParaFactory>().Create();
            text.ParagraphsOS.Add(removed);
            text.ParagraphsOS.Add(kept);
            removed.Contents = TsStringUtils.MakeString("first", ws);
            kept.Contents = TsStringUtils.MakeString("second", ws);
        });
        var payload = new TextParagraphsPayload(
            "CmPossibility.Discussion",
            [Id(kept)],
            [],
            [Id(removed)],
            new Dictionary<string, TextParagraphExpected>
            {
                [Id(removed)] = new("first", removed.StyleName ?? "", TextParagraphsHandler.Digest(removed)),
            });
        var proposal = Proposal(new OperationEnvelope(CanonicalId.Mint(), TextParagraphsOperationKinds.Set, null,
            CanonicalId.FromGuid(item.Guid), payload.ToJson()));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() =>
        {
            var backType = _cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().GetObject(CmPossibilityTags.kguidTranBackTranslation);
            var translation = _cache.ServiceLocator.GetInstance<ICmTranslationFactory>().Create(removed, backType);
            translation.Translation.set_String(ws, TsStringUtils.MakeString("translated later", ws));
        });

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(removed.IsValidObject);
    }

    [Theory]
    [InlineData("translation")]
    [InlineData("note")]
    [InlineData("wordAnalysis")]
    public void SettingParagraphContentsRefusesWhenOwnedWorkChangedAfterTheDryRun(string what)
    {
        IStTxtPara paragraph = null!;
        var ws = _cache.DefaultVernWs;
        var analWs = _cache.DefaultAnalWs;
        var tag = _cache.WritingSystemFactory.GetStrFromWs(ws);
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var text = services.GetInstance<ITextFactory>().Create();
            var contents = services.GetInstance<IStTextFactory>().Create();
            text.ContentsOA = contents;
            paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            contents.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("hello", ws);
        });
        var proposal = Proposal(Operation(StTxtParaContentsOperationKinds.Set, paragraph, new { ws = tag, text = "changed" }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var segment = services.GetInstance<ISegmentFactory>().Create(paragraph, 0, _cache, Guid.NewGuid());
            if (what == "translation")
            {
                segment.FreeTranslation.set_String(analWs, TsStringUtils.MakeString("glossed later", analWs));
            }
            else if (what == "note")
            {
                var note = services.GetInstance<INoteFactory>().Create();
                segment.NotesOS.Add(note);
                note.Content.set_String(analWs, TsStringUtils.MakeString("check this", analWs));
            }
            else
            {
                var wordform = services.GetInstance<IWfiWordformFactory>().Create();
                var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                segment.AnalysesRS.Add(analysis);
            }
        });

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
    }

    [Fact]
    public void SettingParagraphContentsAllowsAnUnrelatedEditAfterTheDryRun()
    {
        var probe = Seed();
        IStTxtPara paragraph = null!;
        var ws = _cache.DefaultVernWs;
        var tag = _cache.WritingSystemFactory.GetStrFromWs(ws);
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var text = services.GetInstance<ITextFactory>().Create();
            var contents = services.GetInstance<IStTextFactory>().Create();
            text.ContentsOA = contents;
            paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            contents.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString("hello", ws);
        });
        var proposal = Proposal(Operation(StTxtParaContentsOperationKinds.Set, paragraph, new { ws = tag, text = "changed" }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(probe.Other));

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.Equal("changed", paragraph.Contents.Text);
    }

    [Theory]
    [InlineData("set")]
    [InlineData("clear")]
    public void ChangingASensesAnalysisRefusesWhenTheOldAnalysisChangedAfterTheDryRun(string mode)
    {
        var (entry, sense, oldMsa, newMsa) = SenseWithTwoAnalyses();
        var proposal = Proposal(mode == "set"
            ? Operation(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, sense, new { @ref = Id(newMsa) })
            : Operation(LexSenseMorphoSyntaxAnalysisOperationKinds.ClearMorphoSyntaxAnalysis, sense, new { }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(oldMsa.MsFeaturesOA));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.Equal(oldMsa, sense.MorphoSyntaxAnalysisRA);
        Assert.True(oldMsa.IsValidObject);
        Assert.NotNull(entry);
    }

    [Fact]
    public void ChangingASensesAnalysisAllowsANewReferenceToTheOldAnalysisAfterTheDryRun()
    {
        var (entry, sense, oldMsa, newMsa) = SenseWithTwoAnalyses();
        var proposal = Proposal(Operation(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, sense,
            new { @ref = Id(newMsa) }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() =>
        {
            var otherSense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(otherSense);
            otherSense.MorphoSyntaxAnalysisRA = oldMsa;
        });

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.Equal(newMsa, sense.MorphoSyntaxAnalysisRA);
    }

    [Fact]
    public void ChangingABundlesAnalysisRefusesWhenTheOldAnalysisChangedAfterTheDryRun()
    {
        ILexEntry entry = null!;
        IMoInflAffMsa oldMsa = null!, newMsa = null!;
        IWfiMorphBundle bundle = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            entry = services.GetInstance<ILexEntryFactory>().Create();
            entry.LexemeFormOA = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            oldMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(oldMsa);
            oldMsa.InflFeatsOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            newMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(newMsa);
            var wordform = services.GetInstance<IWfiWordformFactory>().Create();
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = entry.LexemeFormOA;
            bundle.MsaRA = oldMsa;
        });
        var proposal = Proposal(Operation(MsaReferenceRetargetOperationKinds.SetBundleMsa, bundle,
            new { from = Id(oldMsa), to = Id(newMsa) }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(oldMsa.InflFeatsOA));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.Equal(oldMsa, bundle.MsaRA);
    }

    [Fact]
    public void RetargetingAProhibitionRefusesWhenTheOldAnalysisChangedAfterTheDryRun()
    {
        var (_, _, oldMsa, newMsa) = SenseWithTwoAnalyses();
        IMoMorphAdhocProhib rule = null!;
        NonUndo(() =>
        {
            rule = _cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(rule);
            rule.FirstMorphemeRA = oldMsa;
        });
        var proposal = Proposal(Operation(MsaReferenceRetargetOperationKinds.RetargetProhibitionMorphemes, rule,
            new { from = Id(oldMsa), to = Id(newMsa) }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(oldMsa.MsFeaturesOA));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.Equal(oldMsa, rule.FirstMorphemeRA);
    }

    [Fact]
    public void RetargetingAProhibitionRefusesWhenAComponentAnalysisChangedAfterTheDryRun()
    {
        var (entry, _, oldMsa, newMsa) = SenseWithTwoAnalyses();
        IMoStemMsa component = null!;
        IMoMorphAdhocProhib rule = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            component = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(component);
            component.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            oldMsa.ComponentsRS.Add(component);
            rule = services.GetInstance<IMoMorphAdhocProhibFactory>().Create();
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(rule);
            rule.FirstMorphemeRA = oldMsa;
        });
        var proposal = Proposal(Operation(MsaReferenceRetargetOperationKinds.RetargetProhibitionMorphemes, rule,
            new { from = Id(oldMsa), to = Id(newMsa) }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(component.MsFeaturesOA));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(component.IsValidObject);
    }

    [Fact]
    public void ForcedSenseMergeRefusesWhenTheMergedSensesAnalysisChangedAfterTheDryRun()
    {
        var (entry, merged, oldMsa, newMsa) = SenseWithTwoAnalyses();
        ILexSense survivor = null!;
        NonUndo(() =>
        {
            survivor = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(survivor);
            survivor.MorphoSyntaxAnalysisRA = newMsa;
        });
        var proposal = Proposal(Operation(LexSenseMergeOperationKinds.Merge, merged,
            new { owner = Id(entry), topLevel = true, into = Id(survivor), force = true }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => Edit(oldMsa.MsFeaturesOA));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(merged.IsValidObject);
    }

    [Theory]
    [InlineData(LexEntryRefTags.krtVariant)]
    [InlineData(LexEntryRefTags.krtComplexForm)]
    public void MergingEntriesRefusesWhenSurvivorBecomesLinkedToMergedAfterTheDryRun(int refType)
    {
        var (proposal, merged, survivor) = Merge();
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() =>
        {
            var link = _cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            survivor.EntryRefsOS.Add(link);
            link.RefType = refType;
            link.ComponentLexemesRS.Add(merged);
        });

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(merged.IsValidObject);
    }

    [Fact]
    public void MergingEntriesRefusesWhenALexicalRelationBetweenThemIsAddedAfterTheDryRun()
    {
        var (proposal, merged, survivor) = Merge();
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        NonUndo(() => AddLexRelation(survivor, merged));

        var refusal = Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
                dryRunEffects: dryRun.ExpectedEffects));

        Assert.Equal(PreconditionKind.FootprintDrift, refusal.Kind);
        Assert.True(merged.IsValidObject);
    }

    [Fact]
    public void MergingEntriesAllowsAnUnrelatedLexicalRelationAfterTheDryRun()
    {
        var (proposal, merged, _) = Merge();
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ILexEntry third = null!;
        NonUndo(() =>
        {
            third = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            AddLexRelation(merged, third);
        });
        var id = merged.Guid;

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
    }

    [Fact]
    public void MergingSensesAllowsAWordAnalysisAddedAfterTheDryRun()
    {
        var (entry, merged, oldMsa, _) = SenseWithTwoAnalyses();
        ILexSense survivor = null!;
        NonUndo(() =>
        {
            survivor = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(survivor);
            survivor.MorphoSyntaxAnalysisRA = oldMsa;
        });
        var proposal = Proposal(Operation(LexSenseMergeOperationKinds.Merge, merged,
            new { owner = Id(entry), topLevel = true, into = Id(survivor), force = false }));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        IWfiMorphBundle bundle = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var wordform = services.GetInstance<IWfiWordformFactory>().Create();
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.SenseRA = merged;
        });
        var id = merged.Guid;

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person,
            dryRunEffects: dryRun.ExpectedEffects);

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(id));
        Assert.Equal(survivor, bundle.SenseRA);
    }

    [Fact]
    public void OwnedGraphGuardReferencesWithNoRootsReturnsEmpty()
    {
        Assert.Empty(OwnedGraphGuard.References(_cache, []));
    }

    private (ILexEntry Entry, ILexSense Sense, IMoStemMsa OldMsa, IMoStemMsa NewMsa) SenseWithTwoAnalyses()
    {
        ILexEntry entry = null!;
        ILexSense sense = null!;
        IMoStemMsa oldMsa = null!, newMsa = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            entry = services.GetInstance<ILexEntryFactory>().Create();
            entry.LexemeFormOA = services.GetInstance<IMoStemAllomorphFactory>().Create();
            oldMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(oldMsa);
            oldMsa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            newMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(newMsa);
            sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = oldMsa;
        });
        return (entry, sense, oldMsa, newMsa);
    }

    private void AddLexRelation(ICmObject first, ICmObject second)
    {
        var services = _cache.ServiceLocator;
        var list = _cache.LangProject.LexDbOA.ReferencesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
        var type = services.GetInstance<ILexRefTypeFactory>().Create();
        list.PossibilitiesOS.Add(type);
        var relation = services.GetInstance<ILexReferenceFactory>().Create();
        type.MembersOC.Add(relation);
        relation.TargetsRS.Add(first);
        relation.TargetsRS.Add(second);
    }

    private static JsonElement Json(object value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private (Proposal, ICmObject) Deletion(string what)
    {
        var probe = Seed();
        switch (what)
        {
            case "ruleMember":
            case "ruleConstraint":
                return RuleDeletion(what);
            case "inputMember":
            case "entryMember":
                return InputDeletion(what);
            case "environment":
                IPhEnvironment environment = null!;
                NonUndo(() =>
                {
                    environment = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                    _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
                });
                return (Proposal(Operation(UnusedObjectDeleteOperationKinds.DeleteEnvironment, environment, new { })), environment);
            case "lexemeForm":
                return (Proposal(Operation(LexEntryLexemeFormOperationKinds.DeleteLexemeForm, probe.Entry, new { })), probe.Entry.LexemeFormOA);
            default:
                return (Proposal(Operation(LexEntryRemoveOperationKinds.Remove, probe.Entry,
                    new { lexicon = Id(_cache.LangProject.LexDbOA) })), probe.Entry);
        }
    }

    private (Proposal, ICmObject) RuleDeletion(string what)
    {
        IPhRegularRule rule = null!;
        IPhSimpleContextNC member = null!;
        IPhFeatureConstraint constraint = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var data = _cache.LangProject.PhonologicalDataOA;
            rule = services.GetInstance<IPhRegularRuleFactory>().Create();
            data.PhonRulesOS.Add(rule);
            if (rule.RightHandSidesOS.Count == 0)
                rule.RightHandSidesOS.Add(services.GetInstance<IPhSegRuleRHSFactory>().Create());
            var sequence = services.GetInstance<IPhSequenceContextFactory>().Create();
            rule.RightHandSidesOS[0].LeftContextOA = sequence;
            member = PooledMember(sequence);
            constraint = services.GetInstance<IPhFeatureConstraintFactory>().Create();
            data.FeatConstraintsOS.Add(constraint);
            member.PlusConstrRS.Add(constraint);
        });
        return (Proposal(Operation(PhonologicalRuleDeleteOperationKinds.DeletePhonRules, rule, new { })),
            what == "ruleConstraint" ? constraint : member);
    }

    private (Proposal, ICmObject) InputDeletion(string what)
    {
        ILexEntry entry = null!;
        IPhSequenceContext sequence = null!;
        IPhSimpleContextNC member = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            entry = services.GetInstance<ILexEntryFactory>().Create();
            var process = services.GetInstance<IMoAffixProcessFactory>().Create();
            entry.LexemeFormOA = process;
            sequence = services.GetInstance<IPhSequenceContextFactory>().Create();
            process.InputOS.Add(sequence);
            member = PooledMember(sequence);
        });
        var operation = what == "entryMember"
            ? Operation(LexEntryRemoveOperationKinds.Remove, entry, new { lexicon = Id(_cache.LangProject.LexDbOA) })
            : Operation(AffixProcessMemberDeleteOperationKinds.DeleteInput, sequence, new { });
        return (Proposal(operation), member);
    }

    private IPhSimpleContextNC PooledMember(IPhSequenceContext sequence)
    {
        var member = _cache.ServiceLocator.GetInstance<IPhSimpleContextNCFactory>().Create();
        _cache.LangProject.PhonologicalDataOA.ContextsOS.Add(member);
        member.FeatureStructureRA = NaturalClass();
        sequence.MembersRS.Add(member);
        return member;
    }

    private IPhNCSegments NaturalClass()
    {
        var naturalClass = _cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
        _cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
        return naturalClass;
    }

    private (Proposal, ILexEntry Merged, ILexEntry Survivor) Merge()
    {
        ILexEntry merged = null!, survivor = null!;
        NonUndo(() =>
        {
            merged = Stem("merged");
            survivor = Stem("survivor");
        });
        return (Proposal(Operation(LexEntryMergeOperationKinds.Merge, merged,
            new { lexicon = Id(_cache.LangProject.LexDbOA), into = Id(survivor) })), merged, survivor);

        ILexEntry Stem(string text)
        {
            var entry = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            entry.LexemeFormOA = _cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA.Form.set_String(_cache.DefaultVernWs, TsStringUtils.MakeString(text, _cache.DefaultVernWs));
            return entry;
        }
    }

    private Probe Seed()
    {
        Probe probe = null!;
        NonUndo(() =>
        {
            var services = _cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entry.LexemeFormOA = services.GetInstance<IMoStemAllomorphFactory>().Create();
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var inflType = services.GetInstance<ILexEntryInflTypeFactory>().Create();
            _cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
            inflType.InflFeatsOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            probe = new Probe(entry, services.GetInstance<ILexEntryFactory>().Create(), msa, msa.MsFeaturesOA,
                inflType, inflType.InflFeatsOA, services.GetInstance<ITextFactory>().Create());
        });
        return probe;
    }

    private void Edit(ICmObject item)
    {
        var ws = _cache.DefaultVernWs;
        var text = TsStringUtils.MakeString("edited", ws);
        switch (item)
        {
            case ILexEntry entry: entry.CitationForm.set_String(ws, text); break;
            case IMoForm form: form.Form.set_String(ws, text); break;
            case IText edited: edited.Name.set_String(ws, text); break;
            case IPhSimpleContextNC context: context.FeatureStructureRA = NaturalClass(); break;
            case IPhFeatureConstraint constraint:
                var feature = _cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
                _cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
                constraint.FeatureRA = feature;
                break;
            case IPhEnvironment environment: environment.Name.set_String(ws, text); break;
            case IFsFeatStruc features:
                features.FeatureSpecsOC.Add(_cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create());
                break;
            default: throw new InvalidOperationException(item.ClassName);
        }
    }

    private string Bound(Proposal proposal, ICmObject deleted)
    {
        var effect = Assert.Single(DeletedObjectFootprint.Read(_cache, proposal), item => item.CanonicalId.ToGuid() == deleted.Guid);
        return JsonSerializer.Serialize(effect.Before);
    }

    private static string Id(ICmObject item) => CanonicalId.FromGuid(item.Guid).Value;

    private static OperationEnvelope Operation(string kind, ICmObject target, object after)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(after));
        return new OperationEnvelope(CanonicalId.Mint(), kind, null, CanonicalId.FromGuid(target.Guid), document.RootElement.Clone());
    }

    private static Proposal Proposal(OperationEnvelope operation) =>
        new(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, [operation]);

    private void NonUndo(Action action) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, action);
}
