using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Apply of a Draft that adds an analysis writing system and authors a gloss in it, end to end.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AnalysisWritingSystemApplyTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    private static ComposeStepRequest AddAnalysis(string ws, string? name = null) =>
        new("compose-add-analysis-writing-system",
            name is null
                ? JsonSerializer.SerializeToElement(new { ws })
                : JsonSerializer.SerializeToElement(new { ws, name }),
            null, null);

    private static ComposeStepRequest EditGloss(CanonicalId senseId, string ws, string expectedText, string text) =>
        new("compose-edit-gloss",
            JsonSerializer.SerializeToElement(new
            {
                target = senseId.Value,
                alternatives = new[] { new { writingSystem = ws, expectedText, text } },
            }),
            "edit-gloss", null);

    // Pre-registers the LDML file so in-process Dry Run does not change the store under the Baseline digest.
    private string ProjectWithStoreEntry(string tag)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.ServiceLocator.WritingSystemManager.GetOrSet(tag, out _);
        cache.ServiceLocator.WritingSystemManager.Save();
        new FwDataProjectLoader().SavePrivate(cache);
        return path;
    }

    private static string FinalizedAndDryRun(string path, params ComposeStepRequest[] steps)
    {
        Assert.True(ProposalCommands.New(new(path, Version, "analws", "Analysis writing system"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.Compose(new(path, Version, "analws", steps, null), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        DraftRationale.Author(path, "analws", "Analysis writing system", "Adds an analysis writing system.");
        var finalized = DraftRationale.Finalize(new(path, Version, "analws"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        return finalized.Value.ProposalId;
    }

    [Fact]
    public void AnAddOnlyAnalysisWritingSystemDraftAppliesWithoutForce()
    {
        var path = ProjectWithStoreEntry("en-x-uniq");
        var proposalId = FinalizedAndDryRun(path, AddAnalysis("en-x-uniq"));

        var applied = ProposalCommands.Apply(new(path, Version, proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        using var check = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Contains(check.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems, ws => ws.Id == "en-x-uniq");
    }

    [Fact]
    public void AddingAnAnalysisWritingSystemAndSettingAGlossInItAppliesTogetherWithoutOverwritingDefault()
    {
        const string uniqueWs = "en-x-uniq";
        var path = ProjectWithStoreEntry(uniqueWs);
        var senseId = CanonicalId.FromGuid(pristine.Seed.FirstSenseId);
        string defaultWs;
        string originalGloss;
        using (var initial = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            defaultWs = initial.WritingSystemFactory.GetStrFromWs(initial.DefaultAnalWs);
            originalGloss = initial.ServiceLocator.GetInstance<ILexSenseRepository>()
                .GetObject(pristine.Seed.FirstSenseId).Gloss.get_String(initial.DefaultAnalWs).Text;
        }

        var proposalId = FinalizedAndDryRun(path,
            AddAnalysis(uniqueWs),
            EditGloss(senseId, uniqueWs, "", originalGloss + ".UNIQUE"));

        var applied = ProposalCommands.Apply(new(path, Version, proposalId, TestActors.Person));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        using var check = new FwDataProjectLoader().LoadScratchCopy(path);
        var sense = check.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(pristine.Seed.FirstSenseId);
        Assert.Contains(check.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems, ws => ws.Id == uniqueWs);
        Assert.Equal(originalGloss, sense.Gloss.get_String(check.WritingSystemFactory.GetWsFromStr(defaultWs)).Text);
        Assert.Equal(originalGloss + ".UNIQUE",
            sense.Gloss.get_String(check.WritingSystemFactory.GetWsFromStr(uniqueWs)).Text);
    }

    [Fact]
    public void TheTrialGateAndParseImpactClassifyAddAnalysisAsAlwaysNeutral()
    {
        var project = new ProjectLocator("/none/p.fwdata", "p");
        var add = new OperationEnvelope(CanonicalId.Mint(), LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis,
            target: CanonicalId.FromGuid(Guid.NewGuid()), after: JsonSerializer.SerializeToElement(new { ws = "en-x-uniq" }));
        var gloss = new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
            target: CanonicalId.FromGuid(Guid.NewGuid()),
            after: JsonSerializer.SerializeToElement(new { ws = "en-x-uniq", text = "walk.UNIQUE" }));

        var impact = ParseImpactRegistry.ForKind(LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis);
        Assert.Equal(ParseImpactKind.AlwaysInert, impact.Kind);
        Assert.Equal(TrialExemption.BothTrialAndReadiness, impact.Exemption);
        Assert.Equal(MarkFamily.Inert, MarkRules.For(LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis)!.Family);
        Assert.True(AutonomousTrialGate.ExemptOperations(project, [add]));
        Assert.True(AutonomousTrialGate.ExemptOperations(project, [add, gloss]));
    }

    [Fact]
    public void ComposeRefusesInvalidAndConflictingAnalysisWritingSystemTags()
    {
        var path = pristine.CopyProjectFile();
        Assert.True(ProposalCommands.New(new(path, Version, "bad", "Bad tags"), TestActors.Person).Succeeded);

        var invalid = ProposalCommands.Compose(new(path, Version, "bad", [AddAnalysis("en-")], null), TestActors.Person);
        Assert.False(invalid.Succeeded);
        Assert.Contains("not a valid language tag", invalid.Refusal!.Message, StringComparison.Ordinal);

        var sameBatchRename = ProposalCommands.Compose(new(path, Version, "bad",
            [AddAnalysis("fr", "French"), AddAnalysis("fr", "Other")], null), TestActors.Person);
        Assert.False(sameBatchRename.Succeeded);
        Assert.Contains("already exists", sameBatchRename.Refusal!.Message, StringComparison.Ordinal);

        string existingTag;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(path))
            existingTag = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;
        var rename = ProposalCommands.Compose(new(path, Version, "bad",
            [AddAnalysis(existingTag, "Other")], null), TestActors.Person);
        Assert.False(rename.Succeeded);
        Assert.Contains("already exists", rename.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSlotKeyAgreesWithWhatApplyCanonicalizesAndCatchesAnAliasPair()
    {
        FwDataProjectLoader.Init();
        var spellings = new[] { "en-x-uniq", "fr-FR", "FR-fr" };

        var keys = spellings.Select(tag => Assert.Single(OperationSlotRegistry.Resolve(
            new OperationEnvelope(CanonicalId.Mint(), LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis,
                target: CanonicalId.FromGuid(Guid.NewGuid()),
                after: JsonSerializer.SerializeToElement(new { ws = tag }), rationale: "slot key"))).Discriminator)
            .ToArray();

        Assert.All(keys, (key, index) => Assert.Equal(VernacularWritingSystemPayload.Canonical(spellings[index]), key));
        Assert.Equal(keys[1], keys[2]);
    }
}
