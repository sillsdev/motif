using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Contract matrix for <see cref="OperationParseImpact"/> across Trial-gate and Readiness exemptions.</summary>
public sealed class OperationParseImpactTests
{
    private static readonly ProjectLocator UnusedProject = new("/none/project.fwdata", "project");

    private static OperationEnvelope Op(string kind, CanonicalId? target = null, object? after = null, CanonicalId? entityId = null) =>
        new(CanonicalId.Mint(), kind, entityId: entityId, target: target ?? CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(after ?? new { }));

    private static Proposal Of(params OperationEnvelope[] operations) =>
        new(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), [], operations);

    private static ExpectedEffect Effect(CanonicalId target, string field, IReadOnlyDictionary<string, string>? after = null) =>
        new(target, field, new Dictionary<string, string>(), after ?? new Dictionary<string, string> { ["en"] = "v" });

    private static (OperationEnvelope[] Ops, ExpectedEffect[] Effects) JudgmentRecord(int paragraphs = 2)
    {
        var nbk = CanonicalId.Mint();
        var rec = CanonicalId.Mint();
        var desc = CanonicalId.Mint();
        var ops = new List<OperationEnvelope>
        {
            Op(RnResearchNbkRecordsOperationKinds.Create, nbk, entityId: rec),
            Op(RnGenericRecDescriptionOperationKinds.Create, rec, entityId: desc),
            Op(RnGenericRecTypeOperationKinds.SetType, rec),
            Op(RnGenericRecTitleOperationKinds.Set, rec),
            Op(HumanJudgmentCustomFieldOperationKinds.Set, rec),
        };
        var effects = new List<ExpectedEffect>
        {
            Effect(nbk, SnapshotFields.RnResearchNbkRecords),
            Effect(rec, SnapshotFields.RnGenericRecDescription),
            Effect(rec, SnapshotFields.RnGenericRecType),
            Effect(rec, SnapshotFields.RnGenericRecTitle),
            Effect(rec, SnapshotFields.RnGenericRecMotifHumanJudgment),
        };
        for (var i = 0; i < paragraphs; i++)
        {
            var para = CanonicalId.Mint();
            ops.Add(Op(StTextParagraphsOperationKinds.Create, desc, entityId: para));
            ops.Add(Op(StTxtParaContentsOperationKinds.Set, para));
            effects.Add(Effect(desc, SnapshotFields.StTextParagraphs));
            effects.Add(Effect(para, SnapshotFields.StTxtParaContents));
        }
        return ([.. ops], [.. effects]);
    }

    private static (OperationEnvelope Op, ExpectedEffect Effect) RichString(string field, string ws = "en", CanonicalId? target = null)
    {
        var id = target ?? CanonicalId.Mint();
        var payload = new TextRichStringPayload(field, ws, [new TextRun("text", ws)], new("", TextRunsDigest.Of([])));
        return (
            new OperationEnvelope(CanonicalId.Mint(), TextRichStringOperationKinds.Set, target: id, after: payload.ToJson()),
            Effect(id, TextRichStringOperationKinds.EffectField(field, ws)));
    }

    public static TheoryData<string, string, string> AlwaysNeutralMatrix()
    {
        var data = new TheoryData<string, string, string>
        {
            // #2735 parse-neutral metadata
            { AttributionOperationKinds.AppendToBibliography, SnapshotFields.LexEntryBibliography, OperationParseImpact.MetadataExemptionReason },
            { LexEntryBibliographyOperationKinds.SetBibliography, SnapshotFields.LexEntryBibliography, OperationParseImpact.MetadataExemptionReason },
            { LexEntryBibliographyOperationKinds.ClearBibliography, SnapshotFields.LexEntryBibliography, OperationParseImpact.MetadataExemptionReason },
            { CatalogSourceIdOperationKinds.Set, SnapshotFields.CatalogSourceId, OperationParseImpact.MetadataExemptionReason },
            { CatalogSourceIdOperationKinds.Clear, SnapshotFields.CatalogSourceId, OperationParseImpact.MetadataExemptionReason },
            { LexicalSenseOperationKinds.SetGloss, SnapshotFields.LexSenseGloss, OperationParseImpact.MetadataExemptionReason },
            { LexicalSenseOperationKinds.ClearGloss, SnapshotFields.LexSenseGloss, OperationParseImpact.MetadataExemptionReason },

            // Guide notes
            { EditTextNotesOperationKinds.Set, SnapshotFields.TextSegmentNotes, OperationParseImpact.GuideNotesExemptionReason },

            // Source metadata
            { ScriptureSourceOperationKinds.Create, SnapshotFields.ScriptureSourceItems, OperationParseImpact.SourceExemptionReason },
            { ScriptureSourceOperationKinds.SetName, SnapshotFields.CmPossibilityName, OperationParseImpact.SourceExemptionReason },
            { ScriptureSourceOperationKinds.SetContext, SnapshotFields.CmPossibilityDescription, OperationParseImpact.SourceExemptionReason },
            { ScriptureSourceOperationKinds.SetVersification, SnapshotFields.CmPossibilityMotifSourceVersification, OperationParseImpact.SourceExemptionReason },
            { ScriptureSourceOperationKinds.SetStatus, SnapshotFields.CmPossibilityMotifSourceStatus, OperationParseImpact.SourceExemptionReason },
            { ScriptureSourceOperationKinds.SetPath, SnapshotFields.CmPossibilityMotifSourcePath, OperationParseImpact.SourceExemptionReason },

            // Guide structural, source, and style
            { GdrSectionOperationKinds.Create, SnapshotFields.GuideSections, OperationParseImpact.ProseExemptionReason },
            { GdrSectionOperationKinds.Move, SnapshotFields.GuideSections, OperationParseImpact.ProseExemptionReason },
            { GuideSourceOperationKinds.Create, SnapshotFields.GuideSections, OperationParseImpact.ProseExemptionReason },
            { StyleCreateOperationKinds.Create, SnapshotFields.StyleDefinitions, OperationParseImpact.ProseExemptionReason },

            // #2910 unconditional parse-neutral sense edits
            { LexSenseDefinitionOperationKinds.SetDefinition, SnapshotFields.LexSenseDefinition, OperationParseImpact.SensesExemptionReason },
            { LexSenseDefinitionOperationKinds.ClearDefinition, SnapshotFields.LexSenseDefinition, OperationParseImpact.SensesExemptionReason },
            { LexSenseSensesOperationKinds.Create, SnapshotFields.LexSenseSubsenses, OperationParseImpact.SensesExemptionReason },
            { LexEntrySensesMoveOperationKinds.MoveSenses, SnapshotFields.LexEntrySenses, OperationParseImpact.SensesExemptionReason },
        };

        // #2745 grammar display-label renames
        foreach (var (kind, field) in new (string, string)[]
        {
            (MoInflClassNameOperationKinds.SetName, SnapshotFields.MoInflClassName),
            (MoInflClassNameOperationKinds.ClearName, SnapshotFields.MoInflClassName),
            (MoInflClassAbbreviationOperationKinds.SetAbbreviation, SnapshotFields.MoInflClassAbbreviation),
            (MoInflClassAbbreviationOperationKinds.ClearAbbreviation, SnapshotFields.MoInflClassAbbreviation),
            (MoInflAffixSlotNameOperationKinds.SetName, SnapshotFields.MoInflAffixSlotName),
            (MoInflAffixSlotNameOperationKinds.ClearName, SnapshotFields.MoInflAffixSlotName),
            (MoStemNameNameOperationKinds.SetName, SnapshotFields.MoStemNameName),
            (MoStemNameNameOperationKinds.ClearName, SnapshotFields.MoStemNameName),
            (MoStemNameAbbreviationOperationKinds.SetAbbreviation, SnapshotFields.MoStemNameAbbreviation),
            (MoStemNameAbbreviationOperationKinds.ClearAbbreviation, SnapshotFields.MoStemNameAbbreviation),
            (PhEnvironmentNameOperationKinds.SetName, SnapshotFields.PhEnvironmentName),
            (PhEnvironmentNameOperationKinds.ClearName, SnapshotFields.PhEnvironmentName),
            (PhNaturalClassNameOperationKinds.SetName, SnapshotFields.PhNaturalClassName),
            (PhNaturalClassNameOperationKinds.ClearName, SnapshotFields.PhNaturalClassName),
            (FsFeatDefnNameOperationKinds.SetName, SnapshotFields.FsFeatDefnName),
            (FsFeatDefnNameOperationKinds.ClearName, SnapshotFields.FsFeatDefnName),
            (FsSymFeatValNameOperationKinds.SetName, SnapshotFields.FsSymFeatValName),
            (FsSymFeatValNameOperationKinds.ClearName, SnapshotFields.FsSymFeatValName),
        })
            data.Add(kind, field, OperationParseImpact.MetadataExemptionReason);

        return data;
    }

    [Theory]
    [MemberData(nameof(AlwaysNeutralMatrix))]
    public void EveryAlwaysNeutralOperationPassesBothTrialGateAndReadiness(string kind, string effectField, string expectedReason)
    {
        var target = CanonicalId.Mint();
        var op = Op(kind, target);
        var effect = Effect(target, effectField);

        Assert.True(OperationParseImpact.IsExemptWithoutProject([op]), kind);
        Assert.False(OperationParseImpact.NeedsProjectRead([op]), kind);
        Assert.True(AutonomousTrialGate.ExemptOperations(UnusedProject, [op]), kind);
        Assert.Equal(expectedReason, OperationParseImpact.ExemptionReasonFor(Of(op), [effect]));
    }

    [Fact]
    public void EveryAlwaysNeutralKindAndGrammarLabelKindIsInertInMarkRules()
    {
        Assert.All(OperationParseImpact.AlwaysNeutralKinds, kind =>
            Assert.Equal(MarkFamily.Inert, MarkRules.For(kind)?.Family));
        Assert.All(BlackRecords.ParseNeutralGrammarLabelKinds, kind =>
            Assert.Contains(kind, OperationParseImpact.AlwaysNeutralKinds));
    }

    [Theory]
    [InlineData(GuidePatternOperationKinds.Create)]
    [InlineData(GuidePatternOperationKinds.Retire)]
    [InlineData(GuidePatternOperationKinds.Approve)]
    [InlineData(GuidePatternOperationKinds.Reaffirm)]
    public void GuidePatternOperationsRemainTrialGatedButAreReadinessExempt(string kind)
    {
        var target = CanonicalId.Mint();
        var op = Op(kind, target);
        var effect = Effect(target, SnapshotFields.GuideSections);

        Assert.False(OperationParseImpact.IsExemptWithoutProject([op]), kind);
        Assert.False(OperationParseImpact.NeedsProjectRead([op]), kind);
        Assert.False(AutonomousTrialGate.ExemptOperations(UnusedProject, [op]), kind);
        Assert.Equal(OperationParseImpact.ProseExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(op), [effect]));
    }

    [Fact]
    public void InflClassDescriptionPassesBothAndRejectsNullTargetOrMalformedPayload()
    {
        var (op, effect) = RichString("MoInflClass.Description");

        Assert.True(OperationParseImpact.IsExemptWithoutProject([op]));
        Assert.True(AutonomousTrialGate.ExemptOperations(UnusedProject, [op]));
        Assert.Equal(OperationParseImpact.MetadataExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(op), [effect]));

        var nullTarget = new OperationEnvelope(CanonicalId.Mint(), TextRichStringOperationKinds.Set, target: null, after: op.After);
        var malformed = Op(TextRichStringOperationKinds.Set, after: new { field = "MoInflClass.Description" });
        Assert.False(OperationParseImpact.IsExemptWithoutProject([nullTarget]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(nullTarget), [effect]));
        Assert.False(OperationParseImpact.IsExemptWithoutProject([malformed]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(malformed), [effect]));
        Assert.False(OperationParseImpact.IsExemptWithoutProject(
            [new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss, target: null)]));
    }

    [Fact]
    public void ActiveParserHcValidatesValueTargetAndCountStrictly()
    {
        var hcTarget = CanonicalId.Mint();
        var hc = Op(MoMorphDataActiveParserOperationKinds.Set, hcTarget, new { value = ActiveParserParameters.HermitCrab });
        var xample = Op(MoMorphDataActiveParserOperationKinds.Set, hcTarget, new { value = ActiveParserParameters.XAmple });
        var hcEffect = Effect(hcTarget, SnapshotFields.MoMorphDataActiveParser,
            new Dictionary<string, string> { ["value"] = ActiveParserParameters.HermitCrab });
        var xampleEffect = Effect(hcTarget, SnapshotFields.MoMorphDataActiveParser,
            new Dictionary<string, string> { ["value"] = ActiveParserParameters.XAmple });

        Assert.True(OperationParseImpact.IsExemptWithoutProject([hc]));
        Assert.True(AutonomousTrialGate.ExemptOperations(UnusedProject, [hc]));
        Assert.Equal(OperationParseImpact.ActiveParserExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(hc), [hcEffect]));
        Assert.Equal(OperationParseImpact.ActiveParserExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(hc), []));

        // Injected XAmple effect, wrong target, or extra active-parser effect must fail Readiness.
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(hc), [xampleEffect]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(hc), [hcEffect, xampleEffect]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(hc),
            [Effect(CanonicalId.Mint(), SnapshotFields.MoMorphDataActiveParser,
                new Dictionary<string, string> { ["value"] = ActiveParserParameters.HermitCrab })]));

        Assert.False(OperationParseImpact.IsExemptWithoutProject([xample]));
        Assert.False(OperationParseImpact.NeedsProjectRead([xample]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(xample), [xampleEffect]));
    }

    [Fact]
    public void JudgmentOnlyRecordPassesBothTrialGateAndReadinessAndRejectsStrayOrInjectedEffects()
    {
        var (ops, effects) = JudgmentRecord();

        Assert.True(OperationParseImpact.IsExemptWithoutProject(ops));
        Assert.True(AutonomousTrialGate.ExemptOperations(UnusedProject, ops));
        Assert.Equal(OperationParseImpact.JudgmentExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(ops), effects));

        // Stray paragraph content write without a complete judgment record must stay gated.
        var stray = Op(StTxtParaContentsOperationKinds.Set);
        Assert.False(OperationParseImpact.IsExemptWithoutProject([stray]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(stray), [Effect(stray.Target!.Value, SnapshotFields.StTxtParaContents)]));

        // Injected grammar effect in bound Dry Run must disable Readiness exemption.
        var injected = Effect(CanonicalId.Mint(), SnapshotFields.MoStemMsaMsFeatures);
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(ops), [.. effects, injected]));
    }

    [Fact]
    public void SourceAndApprovalRejectInjectedSourceOrGrammarEffects()
    {
        var sourceTarget = CanonicalId.Mint();
        var wordTarget = CanonicalId.Mint();
        var analysisTarget = CanonicalId.Mint();
        var sourceCreate = Op(ScriptureSourceOperationKinds.Create, sourceTarget);
        var approve = Op(ScriptureApprovalOperationKinds.Approve, sourceTarget);
        var createAnalysis = Op(WfiAnalysisOperationKinds.CreateAnalysis, wordTarget, entityId: CanonicalId.Mint());
        var eval = Op(WfiAnalysisOperationKinds.AddRefEvaluations, analysisTarget, new { member = HumanEvaluationPayload.Approves });

        Assert.False(OperationParseImpact.IsExemptWithoutProject([approve]));
        Assert.False(OperationParseImpact.NeedsProjectRead([approve]));
        Assert.Equal(OperationParseImpact.SourceApprovalReason, OperationParseImpact.ExemptionReasonFor(
            Of(approve, createAnalysis, eval),
            [
                Effect(sourceTarget, SnapshotFields.ScriptureOccurrenceApproval),
                Effect(wordTarget, SnapshotFields.WfiWordformAnalyses),
                Effect(analysisTarget, SnapshotFields.WfiAnalysisEvaluations),
            ]));
        // Without Approve, analysis creation alone is now exempt as a Motif word-decision operation (#2910).
        Assert.True(OperationParseImpact.IsExemptWithoutProject([createAnalysis]));
        Assert.Equal(OperationParseImpact.WordDecisionExemptionReason,
            OperationParseImpact.ExemptionReasonFor(Of(createAnalysis), [Effect(wordTarget, SnapshotFields.WfiWordformAnalyses)]));
        // Any injected Source-family or grammar effect beside a Source op must fail Readiness.
        var sourceEffect = Effect(sourceTarget, SnapshotFields.ScriptureSourceItems);
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(sourceCreate),
            [sourceEffect, Effect(CanonicalId.Mint(), SnapshotFields.WfiWordformAnalyses)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(sourceCreate),
            [sourceEffect, Effect(CanonicalId.Mint(), SnapshotFields.WfiAnalysisEvaluations)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(sourceCreate),
            [sourceEffect, Effect(CanonicalId.Mint(), SnapshotFields.ScriptureOccurrenceApproval)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(sourceCreate),
            [sourceEffect, Effect(CanonicalId.Mint(), SnapshotFields.CmPossibilityName)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(sourceCreate),
            [sourceEffect, Effect(CanonicalId.Mint(), SnapshotFields.CmPossibilityDescription)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(approve),
            [Effect(sourceTarget, SnapshotFields.ScriptureOccurrenceApproval), Effect(CanonicalId.Mint(), SnapshotFields.MoStemMsaMsFeatures)]));
    }

    [Fact]
    public void WritingSystemAddEnforcesPositionTargetAndExactCountIncludingWhenMixed()
    {
        var lp = CanonicalId.Mint();
        var ws1 = Op(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, lp, new { ws = "ta-Latn" });
        var ws2 = Op(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, lp, new { ws = "ta-Deva" });
        var gloss = Op(LexicalSenseOperationKinds.SetGloss);
        var wsEffect = Effect(lp, SnapshotFields.LangProjectWritingSystemVernacular,
            new Dictionary<string, string> { ["ta-Latn"] = "current@1" });
        var glossEffect = Effect(gloss.Target!.Value, SnapshotFields.LexSenseGloss);

        Assert.False(OperationParseImpact.IsExemptWithoutProject([ws1]));
        Assert.True(OperationParseImpact.NeedsProjectRead([ws1]));
        Assert.Equal(OperationParseImpact.WritingSystemAddExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(ws1), [wsEffect]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            Of(ws1), [Effect(lp, SnapshotFields.LangProjectWritingSystemVernacular,
                new Dictionary<string, string> { ["ta-Latn"] = "current@0" })]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            Of(ws1), [Effect(CanonicalId.Mint(), SnapshotFields.LangProjectWritingSystemVernacular,
                new Dictionary<string, string> { ["ta-Latn"] = "current@1" })]));
        // Mixed AddVernacular count mismatch (2 WS ops, 1 WS effect) must fail Readiness.
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(ws1, ws2, gloss), [wsEffect, glossEffect]));
    }

    [Fact]
    public void MixedParseNeutralProposalsPassBothTrialGateAndReadiness()
    {
        var sectionTarget = CanonicalId.Mint();
        var sectionId = CanonicalId.Mint();
        var glossTarget = CanonicalId.Mint();
        var slotTarget = CanonicalId.Mint();
        var gdrCreate = Op(GdrSectionOperationKinds.Create, sectionTarget, entityId: sectionId);
        var setGloss = Op(LexicalSenseOperationKinds.SetGloss, glossTarget);
        var renameSlot = Op(MoInflAffixSlotNameOperationKinds.SetName, slotTarget);
        var renameCreatedSection = Op(CmPossibilityNameOperationKinds.SetName, sectionId, new { ws = "en", text = "Title" });
        var guideNote = Op(EditTextNotesOperationKinds.Set);
        var bib = Op(AttributionOperationKinds.AppendToBibliography);
        var hc = Op(MoMorphDataActiveParserOperationKinds.Set, after: new { value = ActiveParserParameters.HermitCrab });
        var (judgmentOps, judgmentEffects) = JudgmentRecord(1);

        OperationEnvelope[] ops =
        [
            gdrCreate, setGloss, renameSlot, renameCreatedSection, guideNote, bib, hc, .. judgmentOps,
        ];
        ExpectedEffect[] effects =
        [
            Effect(sectionTarget, SnapshotFields.GuideSections),
            Effect(glossTarget, SnapshotFields.LexSenseGloss),
            Effect(slotTarget, SnapshotFields.MoInflAffixSlotName),
            Effect(sectionId, SnapshotFields.CmPossibilityName),
            Effect(guideNote.Target!.Value, SnapshotFields.TextSegmentNotes),
            Effect(bib.Target!.Value, SnapshotFields.LexEntryBibliography),
            Effect(hc.Target!.Value, SnapshotFields.MoMorphDataActiveParser,
                new Dictionary<string, string> { ["value"] = ActiveParserParameters.HermitCrab }),
            .. judgmentEffects,
        ];

        // Created section satisfies renameCreatedSection without even reading the project.
        Assert.True(OperationParseImpact.IsExemptWithoutProject(ops));
        Assert.False(OperationParseImpact.NeedsProjectRead(ops));
        Assert.True(AutonomousTrialGate.ExemptOperations(UnusedProject, ops));
        Assert.Equal(OperationParseImpact.MixedExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(ops), effects));

        // Adding a foreign grammar effect in Dry Run still disables Readiness exemption.
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(ops),
            [.. effects, Effect(CanonicalId.Mint(), SnapshotFields.MoStemMsaMsFeatures)]));
    }

    [Fact]
    public void MixedProposalWithOneParseAffectingOpStillRequiresTrialAndAssessment()
    {
        var gloss = Op(LexicalSenseOperationKinds.SetGloss);
        var slotRename = Op(MoInflAffixSlotNameOperationKinds.SetName);
        var natClassAbbr = Op(PhNaturalClassAbbreviationOperationKinds.SetAbbreviation);
        var citationForm = Op(LexEntryCitationFormOperationKinds.SetCitationForm);

        Assert.False(OperationParseImpact.IsExemptWithoutProject([gloss, slotRename, natClassAbbr]));
        Assert.False(OperationParseImpact.NeedsProjectRead([gloss, slotRename, natClassAbbr]));
        Assert.False(AutonomousTrialGate.ExemptOperations(UnusedProject, [gloss, slotRename, natClassAbbr]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            Of(gloss, slotRename, natClassAbbr),
            [
                Effect(gloss.Target!.Value, SnapshotFields.LexSenseGloss),
                Effect(slotRename.Target!.Value, SnapshotFields.MoInflAffixSlotName),
                Effect(natClassAbbr.Target!.Value, "grammar/phNaturalClass/abbreviation"),
            ]));

        Assert.False(OperationParseImpact.IsExemptWithoutProject([gloss, citationForm]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            Of(gloss, citationForm),
            [
                Effect(gloss.Target!.Value, SnapshotFields.LexSenseGloss),
                Effect(citationForm.Target!.Value, "lexical/lexEntry/citationForm"),
            ]));
    }

    [Theory]
    [InlineData(LexEntryBibliographyOperationKinds.SetBibliography)]
    [InlineData(LexEntryBibliographyOperationKinds.ClearBibliography)]
    public void ABibliographyChangeBesideAParseAffectingOneStillRequiresATrial(string kind)
    {
        var bibliography = Op(kind);
        var citationForm = Op(LexEntryCitationFormOperationKinds.SetCitationForm);

        Assert.False(OperationParseImpact.IsExemptWithoutProject([bibliography, citationForm]));
        Assert.False(AutonomousTrialGate.ExemptOperations(UnusedProject, [bibliography, citationForm]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(bibliography, citationForm),
            [
                Effect(bibliography.Target!.Value, SnapshotFields.LexEntryBibliography),
                Effect(citationForm.Target!.Value, "lexical/lexEntry/citationForm"),
            ]));
    }

    [Theory]
    [InlineData(LexSenseDefinitionOperationKinds.SetDefinition, SnapshotFields.LexSenseDefinition)]
    [InlineData(LexSenseDefinitionOperationKinds.ClearDefinition, SnapshotFields.LexSenseDefinition)]
    [InlineData(LexSenseSensesOperationKinds.Create, SnapshotFields.LexSenseSubsenses)]
    [InlineData(LexEntrySensesMoveOperationKinds.MoveSenses, SnapshotFields.LexEntrySenses)]
    public void UnconditionalSenseOpsFailClosedOnExtraUnexpectedEffect(string kind, string effectField)
    {
        var target = CanonicalId.Mint();
        var op = Op(kind, target);
        var effect = Effect(target, effectField);
        var unexpected = Effect(CanonicalId.Mint(), SnapshotFields.MoStemMsaMsFeatures);

        Assert.Equal(OperationParseImpact.SensesExemptionReason, OperationParseImpact.ExemptionReasonFor(Of(op), [effect]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(op), [effect, unexpected]));
    }

    [Fact]
    public void SenseMsaOnExistingOrClearOrWithoutCallbackFailsClosed()
    {
        var entryId = CanonicalId.Mint();
        var newSenseId = CanonicalId.Mint();
        var existingSenseId = CanonicalId.Mint();
        var msaId = CanonicalId.Mint();
        var createSense = Op(LexEntrySensesOperationKinds.Create, entryId, entityId: newSenseId);
        var msaOnNew = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, newSenseId,
            new { @ref = msaId.Value });
        var msaOnExisting = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, existingSenseId,
            new { @ref = msaId.Value });
        var clearMsa = Op(LexSenseMorphoSyntaxAnalysisOperationKinds.ClearMorphoSyntaxAnalysis, existingSenseId, new { });
        var citation = Op(LexEntryCitationFormOperationKinds.SetCitationForm, entryId);

        // Without project callback, project-read-guarded sense ops fail closed.
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            Of(createSense), [Effect(entryId, SnapshotFields.LexEntrySenses)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            Of(createSense, msaOnNew),
            [Effect(entryId, SnapshotFields.LexEntrySenses), Effect(newSenseId, SnapshotFields.LexSenseMorphoSyntaxAnalysis)]));

        // Existing-sense MSA edit, clearMorphoSyntaxAnalysis, and mixed grammar ops never pass Trial gate.
        Assert.False(OperationParseImpact.IsExemptWithoutProject([msaOnExisting]));
        Assert.False(OperationParseImpact.NeedsProjectRead([msaOnExisting]));
        Assert.False(OperationParseImpact.IsExemptWithoutProject([createSense, msaOnExisting]));
        Assert.False(OperationParseImpact.NeedsProjectRead([createSense, msaOnExisting]));
        Assert.False(OperationParseImpact.IsExemptWithoutProject([clearMsa]));
        Assert.False(OperationParseImpact.NeedsProjectRead([clearMsa]));
        Assert.False(OperationParseImpact.IsExemptWithoutProject([createSense, msaOnNew, citation]));
        Assert.False(OperationParseImpact.NeedsProjectRead([createSense, msaOnNew, citation]));
    }

    [Fact]
    public void WordDecisionTextOpsRequireMotifGenreInPayloadAndEffect()
    {
        var lpId = CanonicalId.Mint();
        var textId = CanonicalId.Mint();
        var contentsId = CanonicalId.Mint();
        var paraId = CanonicalId.Mint();
        var segId = CanonicalId.Mint();
        var wordId = CanonicalId.Mint();

        object CreateTextAfter(bool includeMotifGenre) => includeMotifGenre
            ? new
            {
                name = new { ws = "en", text = "Motif decisions" },
                contents = contentsId.Value,
                genre = "motif",
                paragraphs = new[]
                {
                    new
                    {
                        id = paraId.Value, ws = "qaa",
                        segments = new[] { new { id = segId.Value, words = new[] { wordId.Value } } },
                    },
                },
            }
            : new
            {
                name = new { ws = "en", text = "Corpus text" },
                contents = contentsId.Value,
                paragraphs = new[]
                {
                    new
                    {
                        id = paraId.Value, ws = "qaa",
                        segments = new[] { new { id = segId.Value, words = new[] { wordId.Value } } },
                    },
                },
            };

        object AppendAfter(bool includeMotifGenre) => includeMotifGenre
            ? new
            {
                genre = "motif",
                paragraphs = new[]
                {
                    new
                    {
                        id = paraId.Value, ws = "qaa", text = "tok",
                        segments = new[] { new { id = segId.Value, beginOffset = 0, words = new[] { wordId.Value } } },
                    },
                },
            }
            : new
            {
                paragraphs = new[]
                {
                    new
                    {
                        id = paraId.Value, ws = "qaa", text = "tok",
                        segments = new[] { new { id = segId.Value, beginOffset = 0, words = new[] { wordId.Value } } },
                    },
                },
            };

        var createMotif = Op(LangProjectTextsOperationKinds.Create, lpId, CreateTextAfter(true), entityId: textId);
        var createCorpus = Op(LangProjectTextsOperationKinds.Create, lpId, CreateTextAfter(false), entityId: textId);
        var appendMotif = Op(LangProjectTextsAppendOperationKinds.Append, textId, AppendAfter(true));
        var appendCorpus = Op(LangProjectTextsAppendOperationKinds.Append, textId, AppendAfter(false));

        var motifGenreEffect = new Dictionary<string, string> { ["genre"] = MotifGenre.Name };
        var corpusGenreEffect = new Dictionary<string, string> { ["genre"] = MotifCorpusGenre.Name };

        Assert.True(OperationParseImpact.IsExemptWithoutProject([createMotif]));
        Assert.Equal(OperationParseImpact.WordDecisionExemptionReason,
            OperationParseImpact.ExemptionReasonFor(Of(createMotif), [Effect(lpId, SnapshotFields.LangProjectTexts, motifGenreEffect)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(createMotif), [Effect(lpId, SnapshotFields.LangProjectTexts, corpusGenreEffect)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(createMotif), [Effect(lpId, SnapshotFields.LangProjectTexts)]));

        Assert.False(OperationParseImpact.IsExemptWithoutProject([createCorpus]));
        Assert.False(OperationParseImpact.NeedsProjectRead([createCorpus]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(createCorpus), [Effect(lpId, SnapshotFields.LangProjectTexts, corpusGenreEffect)]));

        Assert.True(OperationParseImpact.IsExemptWithoutProject([appendMotif]));
        Assert.Equal(OperationParseImpact.WordDecisionExemptionReason,
            OperationParseImpact.ExemptionReasonFor(Of(appendMotif), [Effect(textId, LangProjectTextsAppendOperationKinds.Field, motifGenreEffect)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(appendMotif), [Effect(textId, LangProjectTextsAppendOperationKinds.Field, corpusGenreEffect)]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(appendMotif), [Effect(textId, LangProjectTextsAppendOperationKinds.Field)]));

        Assert.False(OperationParseImpact.IsExemptWithoutProject([appendCorpus]));
        Assert.False(OperationParseImpact.NeedsProjectRead([appendCorpus]));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(appendCorpus), [Effect(textId, LangProjectTextsAppendOperationKinds.Field, corpusGenreEffect)]));
    }

    [Theory]
    [InlineData(LangProjectTextsTagOperationKinds.Add, LangProjectTextsTagOperationKinds.Field)]
    [InlineData(LangProjectWordformsOperationKinds.Create, SnapshotFields.LangProjectWordforms)]
    [InlineData(WfiAnalysisOperationKinds.CreateAnalysis, SnapshotFields.WfiWordformAnalyses)]
    [InlineData(WfiAnalysisAgentEvaluationOperationKinds.Add, SnapshotFields.WfiAnalysisEvaluations)]
    [InlineData(WfiAnalysisAgentEvaluationOperationKinds.Remove, SnapshotFields.WfiAnalysisEvaluations)]
    public void NonHumanWordDecisionOpsAreTrialAndReadinessExempt(string kind, string effectField)
    {
        var target = CanonicalId.Mint();
        var op = Op(kind, target);
        var effect = Effect(target, effectField);

        Assert.True(OperationParseImpact.IsExemptWithoutProject([op]), kind);
        Assert.False(OperationParseImpact.NeedsProjectRead([op]), kind);
        Assert.True(AutonomousTrialGate.ExemptOperations(UnusedProject, [op]), kind);
        Assert.Equal(OperationParseImpact.WordDecisionExemptionReason,
            OperationParseImpact.ExemptionReasonFor(Of(op), [effect]));
    }

    [Theory]
    [InlineData(WfiAnalysisOperationKinds.AddRefEvaluations, SnapshotFields.WfiAnalysisEvaluations)]
    [InlineData(WfiAnalysisOperationKinds.RemoveRefEvaluations, SnapshotFields.WfiAnalysisEvaluations)]
    [InlineData(WfiWordformSpellingStatusOperationKinds.SetSpellingStatus, SnapshotFields.WfiWordformSpellingStatus)]
    public void HumanWordDecisionGateOpsStayTrialGatedForAgentsButAreReadinessExemptForPersons(string kind, string effectField)
    {
        var target = CanonicalId.Mint();
        var op = Op(kind, target);
        var effect = Effect(target, effectField);

        Assert.False(OperationParseImpact.IsExemptWithoutProject([op]), kind);
        Assert.False(OperationParseImpact.NeedsProjectRead([op]), kind);
        Assert.False(AutonomousTrialGate.ExemptOperations(UnusedProject, [op]), kind);
        Assert.NotNull(OperationParseImpact.ExemptionReasonFor(Of(op), [effect]));
    }

    [Fact]
    public void EmptyProposalIsNeverExempt()
    {
        Assert.False(OperationParseImpact.IsExemptWithoutProject([]));
        Assert.False(OperationParseImpact.NeedsProjectRead([]));
        Assert.False(AutonomousTrialGate.ExemptOperations(UnusedProject, []));
        Assert.Null(OperationParseImpact.ExemptionReasonFor(Of(), []));
    }

    // FieldWorks places a rule or affix template in a stratum by its name, so renaming one can change parses.
    [Theory]
    [InlineData(PhSegmentRuleNameOperationKinds.SetName, SnapshotFields.PhSegmentRuleName)]
    [InlineData(PhSegmentRuleNameOperationKinds.ClearName, SnapshotFields.PhSegmentRuleName)]
    [InlineData(MoInflAffixTemplateNameOperationKinds.SetName, SnapshotFields.MoInflAffixTemplateName)]
    [InlineData(MoInflAffixTemplateNameOperationKinds.ClearName, SnapshotFields.MoInflAffixTemplateName)]
    public void AnAgentsRuleOrTemplateRenameIsStoppedByTheGateWithoutATrial(string kind, string effectField)
    {
        var root = MachineScope.UniqueScratch("opi-gate-");
        try
        {
            using var fixture = new TrialsTests.ProjectFixture(root);
            var proposalId = CanonicalId.Mint("proposal/");
            var target = CanonicalId.Mint();
            var op = Op(kind, target);
            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string> { ["grammar"] = "1.0" },
                proposalId = proposalId.Value,
                operations = new[]
                {
                    new { operationId = op.OperationId.Value, kind, target = target.Value, after = new { } },
                },
            });
            var content = ProposalJsonParser.Parse(proposalJson);
            var digest = IntentDigest.Compute(content);
            var proposals = new ProposalRepository(fixture.Database);
            proposals.SaveRevision(new ProposalRevisionRecord(proposalId, digest, proposalJson,
                "proposed", null, null, null), TestActors.Person.Identity);
            proposals.SetAnchor(proposalId, PublishedDryRunCodec.WriteAnchor(new BoundDryRunAnchor(
                digest, "sha256:" + new string('3', 64), "sha256:" + new string('2', 64),
                "1.0.0", "11.0.0", "projection-v1", "2026-09-24T11:00:00Z")));
            var record = proposals.Get(proposalId);
            var config = new ProjectConfiguration(
                [new AssessmentScopeConfiguration("default", "all wordforms", "pangloss", [], TimeSpan.FromSeconds(1))], false,
                reviewWordSets: [new("gold", "Gold", "regression", null, "gold.jsonl")], gateWordSets: ["gold"]);

            var decision = ApplyAuthorization.Evaluate(fixture.Database, fixture.Project, record, content,
                ProposalRecordMapping.ToManifest(record), TestActors.Agent, FakeParser.ExecutablePath, null,
                configuration: config);

            Assert.True(decision.GatesApply);
            Assert.NotNull(decision.GateRefusal);
            Assert.Null(OperationParseImpact.ExemptionReasonFor(content, [Effect(target, effectField)]));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(LexicalSenseOperationKinds.SetGloss, SnapshotFields.LexSenseGloss)]
    [InlineData(AttributionOperationKinds.AppendToBibliography, SnapshotFields.LexEntryBibliography)]
    [InlineData(LexEntryBibliographyOperationKinds.SetBibliography, SnapshotFields.LexEntryBibliography)]
    [InlineData(LexEntryBibliographyOperationKinds.ClearBibliography, SnapshotFields.LexEntryBibliography)]
    [InlineData(CatalogSourceIdOperationKinds.Set, SnapshotFields.CatalogSourceId)]
    [InlineData(MoInflAffixSlotNameOperationKinds.SetName, SnapshotFields.MoInflAffixSlotName)]
    [InlineData(EditTextNotesOperationKinds.Set, SnapshotFields.TextSegmentNotes)]
    public void ApplyAuthorizationExemptsMetadataLabelRenameAndEditTextNotesWithoutATrial(string kind, string effectField)
    {
        var root = MachineScope.UniqueScratch("opi-auth-");
        try
        {
            using var fixture = new TrialsTests.ProjectFixture(root);
            var proposalId = CanonicalId.Mint("proposal/");
            var target = CanonicalId.Mint();
            var op = Op(kind, target);
            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string> { [kind.Split('/')[0]] = "1.0" },
                proposalId = proposalId.Value,
                operations = new[]
                {
                    new { operationId = op.OperationId.Value, kind, target = target.Value, after = new { } },
                },
            });
            var content = ProposalJsonParser.Parse(proposalJson);
            var proposals = new ProposalRepository(fixture.Database);
            proposals.SaveRevision(new ProposalRevisionRecord(proposalId, IntentDigest.Compute(content), proposalJson,
                "proposed", null, null, null), TestActors.Person.Identity);
            var saved = new TrialsTests.SavedProposal(proposalId, proposalJson, IntentDigest.Compute(content));
            var before = fixture.RecordPinnedAssessmentPair(saved, "after", AssessmentKinds.Coverage);
            var jobId = fixture.CreateJob(proposalJson, "2026-09-24T11:00:00Z", "trial", ["after"],
                effects: [Effect(target, effectField)], baselineAssessmentIds: [before]);
            var published = PublishedDryRunCodec.ReadPublished(
                new JobRepository(fixture.Database).Get(jobId)!.DryRunJson!);
            proposals.SetAnchor(proposalId, PublishedDryRunCodec.WriteAnchor(published.Anchor));

            var record = new ProposalRepository(fixture.Database).Get(proposalId);
            var manifest = ProposalRecordMapping.ToManifest(record);
            var config = new ProjectConfiguration(
                [new AssessmentScopeConfiguration("default", "all wordforms", "pangloss", [], TimeSpan.FromSeconds(1))], false,
                reviewWordSets: [new("gold", "Gold", "regression", null, "gold.jsonl")], gateWordSets: ["gold"]);

            var decision = ApplyAuthorization.Evaluate(fixture.Database, fixture.Project, record, content, manifest,
                TestActors.Agent, FakeParser.ExecutablePath, null, configuration: config);

            Assert.False(decision.Readiness.CorrectnessAssessmentRequired);
            Assert.NotNull(decision.Readiness.CorrectnessAssessmentExemptionReason);
            Assert.False(decision.GatesApply);
            Assert.Null(decision.GateRefusal);
            Assert.True(decision.Authorized(force: false), string.Join("; ", decision.Readiness.Reasons));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
