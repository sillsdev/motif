using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class CompoundRuleDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string DraftName = "compound-rule";

    [Fact]
    public void TheComposerStagesOneDisabledWriteInTheDraftAndRefusesAStaleOrUnknownRuleWithoutChangingIt()
    {
        var (path, ruleId) = ProjectWithOneEnabledCompoundRule();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Turn off a compound rule"), TestActors.Person).Succeeded);

        var stale = Compose(path, new { target = ruleId, expectedDisabled = true, disabled = false });
        Assert.False(stale.Succeeded);
        Assert.Contains("expected Disabled=True", stale.Refusal!.Message, StringComparison.Ordinal);

        var unknownId = CanonicalId.Mint();
        var unknown = Compose(path, new { target = unknownId.Value, expectedDisabled = false, disabled = true });
        Assert.False(unknown.Succeeded);
        Assert.Contains(unknownId.ToGuid().ToString("D"), unknown.Refusal!.Message, StringComparison.Ordinal);
        Assert.Contains("not found", unknown.Refusal.Message, StringComparison.Ordinal);

        var before = DraftBytes(path);
        Assert.DoesNotContain(MoCompoundRuleDisabledOperationKinds.SetDisabled, before, StringComparison.Ordinal);

        var staged = Compose(path, new { target = ruleId, expectedDisabled = false, disabled = true });
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var operation = Assert.Single(staged.Value!.Operations);
        Assert.Equal(MoCompoundRuleDisabledOperationKinds.SetDisabled, operation.Kind);
        Assert.Contains(MoCompoundRuleDisabledOperationKinds.SetDisabled, DraftBytes(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheNoDefaultCompoundingComposerStagesOneWriteInTheDraftAndRefusesAStaleValue()
    {
        var (path, _) = ProjectWithOneEnabledCompoundRule();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Turn off default compounding"), TestActors.Person).Succeeded);

        var stale = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-no-default-compounding",
            JsonSerializer.Serialize(new { expectedNoDefaultCompounding = true, noDefaultCompounding = false })), TestActors.Person);
        Assert.False(stale.Succeeded);
        Assert.Contains("expected NoDefaultCompounding=True", stale.Refusal!.Message, StringComparison.Ordinal);

        var staged = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-no-default-compounding",
            JsonSerializer.Serialize(new { expectedNoDefaultCompounding = false, noDefaultCompounding = true })), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var operation = Assert.Single(staged.Value!.Operations);
        Assert.Equal(MoMorphDataNoDefaultCompoundingOperationKinds.Set, operation.Kind);
        Assert.Contains(MoMorphDataNoDefaultCompoundingOperationKinds.Set, DraftBytes(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheNotOnCliticsComposerStagesOneWriteInTheDraftAndRefusesAStaleValue()
    {
        var (path, _) = ProjectWithOneEnabledCompoundRule();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Run rules on clitics"), TestActors.Person).Succeeded);

        var stale = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-not-on-clitics",
            JsonSerializer.Serialize(new { expectedNotOnClitics = false, notOnClitics = true })), TestActors.Person);
        Assert.False(stale.Succeeded);
        Assert.Contains("expected NotOnClitics=False", stale.Refusal!.Message, StringComparison.Ordinal);

        var staged = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-not-on-clitics",
            JsonSerializer.Serialize(new { expectedNotOnClitics = true, notOnClitics = false })), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var operation = Assert.Single(staged.Value!.Operations);
        Assert.Equal(MoMorphDataNotOnCliticsOperationKinds.Set, operation.Kind);
        Assert.Contains(MoMorphDataNotOnCliticsOperationKinds.Set, DraftBytes(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheAffixMaxAppsComposerStagesOneWriteAndRefusesWithRegisteredCodes()
    {
        string path, affix, stem;
        using (var cache = pristine.NewScratch())
        {
            IMoInflAffMsa inflectional = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                inflectional = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(inflectional);
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
            affix = CanonicalId.FromGuid(inflectional.Guid).Value;
            stem = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId)
                .MorphoSyntaxAnalysesOC.First().Guid).Value;
        }
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Repeat an affix"), TestActors.Person).Succeeded);
        CommandOutcome<ComposedOperationsResponse> Intent(object body) => ProposalCommands.ComposeIntent(new(path, Version,
            DraftName, "compose-set-affix-max-apps", JsonSerializer.Serialize(body)), TestActors.Person);

        var notAffix = Intent(new { msa = stem, expectedMaxApps = 1, maxApps = 2 });
        Assert.False(notAffix.Succeeded);
        Assert.Equal(RefusalCodes.AffixMaxAppsNotAffixMsa, notAffix.Refusal!.Code);

        var tooMany = Intent(new { msa = affix, expectedMaxApps = 1, maxApps = 99 });
        Assert.False(tooMany.Succeeded);
        Assert.Equal(RefusalCodes.AffixMaxAppsInvalidCount, tooMany.Refusal!.Code);

        var stale = Intent(new { msa = affix, expectedMaxApps = 2, maxApps = 3 });
        Assert.False(stale.Succeeded);
        Assert.Equal(RefusalCodes.AffixMaxAppsStale, stale.Refusal!.Code);

        var staged = Intent(new { msa = affix, expectedMaxApps = 1, maxApps = 2 });
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var operation = Assert.Single(staged.Value!.Operations);
        Assert.Equal(MoMorphDataAffixMaxAppsOperationKinds.Set, operation.Kind);
        Assert.Contains(MoMorphDataAffixMaxAppsOperationKinds.Set, DraftBytes(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheMaxRootsComposerSaysWhenTheCountIsAlreadyInUseAndStagesNothing()
    {
        var (path, _) = ProjectWithOneEnabledCompoundRule();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Longer compounds"), TestActors.Person).Succeeded);

        var unchanged = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-max-roots",
            JsonSerializer.Serialize(new { maxRoots = 2 })), TestActors.Person);

        Assert.True(unchanged.Succeeded, unchanged.Refusal?.Message);
        Assert.Empty(unchanged.Value!.Operations);
        var advisory = Assert.Single(unchanged.Value.Advisories!);
        Assert.Equal(ComposeAdvisoryCodes.NothingStaged, advisory.Code);
        Assert.DoesNotContain(MoMorphDataMaxRootsOperationKinds.Set, DraftBytes(path), StringComparison.Ordinal);
    }

    [Fact]
    public void TheActiveParserComposerStagesOneWriteInTheDraftAndRefusesAStaleValue()
    {
        var (path, _) = ProjectWithOneEnabledCompoundRule();
        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Switch the active parser"), TestActors.Person).Succeeded);

        var stale = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-active-parser",
            JsonSerializer.Serialize(new { expectedActiveParser = "HC", activeParser = "XAmple" })), TestActors.Person);
        Assert.False(stale.Succeeded);
        Assert.Contains("expected ActiveParser=HC", stale.Refusal!.Message, StringComparison.Ordinal);

        var staged = ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-set-active-parser",
            JsonSerializer.Serialize(new { activeParser = "HC" })), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var operation = Assert.Single(staged.Value!.Operations);
        Assert.Equal(MoMorphDataActiveParserOperationKinds.Set, operation.Kind);
        Assert.Contains(MoMorphDataActiveParserOperationKinds.Set, DraftBytes(path), StringComparison.Ordinal);
    }

    private static CommandOutcome<ComposedOperationsResponse> Compose(string path, object intent) =>
        ProposalCommands.ComposeIntent(new(path, Version, DraftName, "compose-edit-compound-rule",
            JsonSerializer.Serialize(intent)), TestActors.Person);

    private (string Path, string RuleId) ProjectWithOneEnabledCompoundRule()
    {
        using var cache = pristine.NewScratch();
        var rule = cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Disabled = false;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return (cache.ProjectId.Path, CanonicalId.FromGuid(rule.Guid).Value);
    }

    private static string DraftBytes(string path)
    {
        var result = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<string>.Success(new ProposalRepository(database).GetDraft(DraftName).ProposalJson!));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }
}
