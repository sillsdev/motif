using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AuthorCompoundRuleDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Verb = "compose-author-compound-rule";

    [Fact]
    public void ADraftStagesAnEndocentricAndAnExocentricRuleThenDryRunsAndAppliesThem()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var noun = Id(pristine.Seed.PartOfSpeechId);
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, Version, "compounds", "Author compounds"), TestActors.Person).Succeeded);
        var endocentric = ProposalCommands.ComposeIntent(new(path, Version, "compounds", Verb,
            Json(new { kind = "endocentric", name = "N+N", left = noun, right = noun })), TestActors.Person);
        Assert.True(endocentric.Succeeded, endocentric.Refusal?.Message);
        var exocentric = ProposalCommands.ComposeIntent(new(path, Version, "compounds", Verb,
            Json(new { kind = "exocentric", left = noun, right = noun, result = noun })), TestActors.Person);
        Assert.True(exocentric.Succeeded, exocentric.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, "compounds", "Compounds that were listed as allomorphs.").Succeeded);

        var proposal = ReadFinal(path, "compounds");
        var creates = proposal.Operations.Where(operation => operation.Kind == CompoundRuleCreateOperationKinds.Create).ToArray();
        Assert.Equal(2, creates.Length);
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadPrivateCache(path), "compound rules");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        var statements = dry.ExpectedEffects.Where(effect => effect.Field == SnapshotFields.MoMorphDataCompoundRules)
            .Select(effect => effect.Preview!.Value.GetProperty("compounds").GetString()).ToArray();
        Assert.Contains(statements, text => text!.StartsWith("endocentric:", StringComparison.Ordinal));
        Assert.Contains(statements, text => text!.StartsWith("exocentric:", StringComparison.Ordinal));

        ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var rules = cache.LangProject.MorphologicalDataOA.CompoundRulesOS;
        Assert.Equal(2, rules.Count);
        Assert.IsAssignableFrom<IMoEndoCompound>(rules[0]);
        Assert.IsAssignableFrom<IMoExoCompound>(rules[1]);
    }

    [Fact]
    public void ADraftRefusesAnExocentricRuleWithoutAResultAnUnknownCategoryAndADuplicate()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var noun = Id(pristine.Seed.PartOfSpeechId);
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, Version, "bad", "Bad compounds"), TestActors.Person).Succeeded);

        var noResult = ProposalCommands.ComposeIntent(new(path, Version, "bad", Verb,
            Json(new { kind = "exocentric", left = noun, right = noun })), TestActors.Person);
        Assert.False(noResult.Succeeded);
        Assert.Contains("needs a result category", noResult.Refusal!.Message, StringComparison.Ordinal);

        var unknown = ProposalCommands.ComposeIntent(new(path, Version, "bad", Verb,
            Json(new { kind = "endocentric", left = noun, right = CanonicalId.Mint().Value })), TestActors.Person);
        Assert.Equal(RefusalCodes.CompoundRuleInvalidCategory, unknown.Refusal!.Code);

        var intent = Json(new { kind = "endocentric", left = noun, right = noun });
        Assert.True(ProposalCommands.ComposeIntent(new(path, Version, "bad", Verb, intent), TestActors.Person).Succeeded);
        var duplicate = ProposalCommands.ComposeIntent(new(path, Version, "bad", Verb, intent), TestActors.Person);
        Assert.Equal(RefusalCodes.CompoundRuleDuplicate, duplicate.Refusal!.Code);
    }

    [Fact]
    public void ADraftTakesMemberExceptionFeaturesAndAResultClassAndRefusesUnknownOnesWithTheirCodes()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var noun = Id(pristine.Seed.PartOfSpeechId);
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, Version, "limits", "Limited compounds"), TestActors.Person).Succeeded);

        var unknownFeature = ProposalCommands.ComposeIntent(new(path, Version, "limits", Verb,
            Json(new { kind = "endocentric", left = noun, right = noun, leftExceptionFeatures = new[] { CanonicalId.Mint().Value } })), TestActors.Person);
        Assert.Equal(RefusalCodes.CompoundRuleInvalidExceptionFeature, unknownFeature.Refusal!.Code);
        var unknownClass = ProposalCommands.ComposeIntent(new(path, Version, "limits", Verb,
            Json(new { kind = "exocentric", left = noun, right = noun, result = noun, resultInflectionClass = CanonicalId.Mint().Value })), TestActors.Person);
        Assert.Equal(RefusalCodes.CompoundRuleInvalidInflectionClass, unknownClass.Refusal!.Code);
        var empty = ProposalCommands.ComposeIntent(new(path, Version, "limits", Verb,
            Json(new { kind = "endocentric", left = noun, right = noun, rightExceptionFeatures = Array.Empty<string>() })), TestActors.Person);
        Assert.False(empty.Succeeded);
    }

    [Fact]
    public void AFeatureStagedInTheDraftCanBeNamedByTheCompoundRuleAndApplied()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var noun = Id(pristine.Seed.PartOfSpeechId);
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, Version, "staged", "Staged feature"), TestActors.Person).Succeeded);
        var feature = ProposalCommands.ComposeIntent(new(path, Version, "staged", "compose-author-exception-feature",
            Json(new { name = "Compoundable", ws })), TestActors.Person);
        Assert.True(feature.Succeeded, feature.Refusal?.Message);
        var featureId = Assert.Single(feature.Value!.Operations,
            item => item.Kind == "lists/cmPossibilityList/createPossibilities").EntityId!;
        var rule = ProposalCommands.ComposeIntent(new(path, Version, "staged", Verb,
            Json(new { kind = "endocentric", left = noun, right = noun, leftExceptionFeatures = new[] { featureId } })), TestActors.Person);
        Assert.True(rule.Succeeded, rule.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, "staged", "Restricted compound.").Succeeded);

        var proposal = ReadFinal(path, "staged");
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadPrivateCache(path), "staged compound");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var applied = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.Equal(CanonicalId.Parse(featureId).ToGuid(), Assert.Single(applied.LeftMsaOA.ProdRestrictRC).Guid);
    }

    [Fact]
    public void AMemberInflectionFeatureStagedInTheDraftCanBeNamedByTheCompoundRuleAndApplied()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var noun = Id(pristine.Seed.PartOfSpeechId);
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, Version, "member-feats", "Compound member features"), TestActors.Person).Succeeded);
        var batch = ProposalCommands.ComposeBatch(new(path, Version, "member-feats", $$$"""
            {"intents":[
              {"verb":"compose-author-inflection-feature","as":"num","intent":{"name":"Number","ws":"{{{ws}}}","values":[{"name":"Singular","abbreviation":"sg"}]}},
              {"verb":"compose-add-inflection-feature-value","as":"pl","intent":{"feature":"@num","name":"Plural","abbreviation":"pl","ws":"{{{ws}}}"}},
              {"verb":"compose-author-compound-rule","intent":{"kind":"endocentric","name":"N+N","left":"{{{noun}}}","right":"{{{noun}}}","head":"right","leftFeatures":[{"feature":"@num","value":"@pl"}]}}]}
            """), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, "member-feats", "Compound rule with non-head member inflection feature.").Succeeded);

        var proposal = ReadFinal(path, "member-feats");
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadPrivateCache(path), "member features compound");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        var ruleEffect = Assert.Single(dry.ExpectedEffects, effect => effect.Field == SnapshotFields.MoMorphDataCompoundRules);
        Assert.Contains("a left stem has inflection features 'Number:Plural'",
            ruleEffect.Preview!.Value.GetProperty("compounds").GetString(), StringComparison.Ordinal);
        ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var applied = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(applied.LeftMsaOA.MsFeaturesOA.FeatureSpecsOC));
        Assert.Equal("Number", spec.FeatureRA.Name.get_String(cache.DefaultAnalWs).Text);
        Assert.Equal("Plural", spec.ValueRA.Name.get_String(cache.DefaultAnalWs).Text);
    }

    [Fact]
    public void ADraftCreatedCompoundRuleGetsDependsOnForBeforeCompoundingAndAppliesEvenWhenSortedFirst()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var noun = Id(pristine.Seed.PartOfSpeechId);
        new FwDataProjectLoader().SavePrivate(cache);
        Assert.True(ProposalCommands.New(new(path, Version, "compound-ibc", "Compound with before-compounding"), TestActors.Person).Succeeded);
        var batch = ProposalCommands.ComposeBatch(new(path, Version, "compound-ibc", $$$"""
            {"intents":[
              {"verb":"compose-author-compound-rule","as":"nn","intent":{"kind":"endocentric","name":"N+N","left":"{{{noun}}}","right":"{{{noun}}}","head":"right"}},
              {"verb":"compose-edit-compound-rule","intent":{"target":"@nn","inflectBeforeCompounding":true,"deriveBeforeCompounding":true}}]}
            """), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.True(DraftRationale.Write(path, Version, "compound-ibc", "Compound rule with before-compounding.").Succeeded);

        var proposal = ReadFinal(path, "compound-ibc");
        var createOp = Assert.Single(proposal.Operations, operation => operation.Kind == CompoundRuleCreateOperationKinds.Create);
        var setInflect = Assert.Single(proposal.Operations, operation => operation.Kind == MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetInflect);
        var setDerive = Assert.Single(proposal.Operations, operation => operation.Kind == MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetDerive);
        Assert.Contains(setInflect.DependsOn, dependency => dependency.OperationId == createOp.OperationId);
        Assert.Contains(setDerive.DependsOn, dependency => dependency.OperationId == createOp.OperationId);

        // Reverse operation order to prove execution relies on dependsOn rather than array position.
        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadPrivateCache(path), "compound ibc");
        var dry = ProposalDryRunner.Run(scratch, reversed);
        ProposalApplier.Apply(cache, reversed, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var applied = Assert.IsAssignableFrom<IMoEndoCompound>(Assert.Single(cache.LangProject.MorphologicalDataOA.CompoundRulesOS));
        Assert.True(CompoundRuleBeforeCompoundingParserParameters.Read(
            cache.LangProject.MorphologicalDataOA.ParserParameters, applied.Guid, BeforeCompoundingOption.InflectBeforeCompounding));
        Assert.True(CompoundRuleBeforeCompoundingParserParameters.Read(
            cache.LangProject.MorphologicalDataOA.ParserParameters, applied.Guid, BeforeCompoundingOption.DeriveBeforeCompounding));
    }

    [Fact]
    public void TheVerbIsOfferedToAnAgentAsADraftComposer()
    {
        var descriptor = Assert.Single(ProposalCommands.ComposerDescriptors, composer => composer.Verb == Verb);
        Assert.True(descriptor.IsAgentTool);
        Assert.Contains(Verb, ProposalCommands.DraftComposers.Keys);
    }

    private static Proposal ReadFinal(string path, string draft)
    {
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var stored = ProjectStoreCommand.Run<Proposal>(path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!)));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        return stored.Value!;
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
    private static string Json(object value) => JsonSerializer.Serialize(value);
}
