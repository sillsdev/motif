using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class EditCompoundRuleComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly SeededProject _seed;

    public EditCompoundRuleComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _seed = pristine.Seed;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void BuildAuthorsOneExplicitDisabledFieldWriteForEachCompoundRuleKind()
    {
        var endocentric = CreateEndocentricRule(disabled: false);
        var exocentric = CreateExocentricRule(disabled: true);

        var endoWrite = Assert.Single(EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(endocentric), false, true)));
        var exoWrite = Assert.Single(EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(exocentric), true, false)));

        AssertDisabledWrite(endoWrite, endocentric.Guid, true);
        AssertDisabledWrite(exoWrite, exocentric.Guid, false);
        Assert.False(endocentric.Disabled);
        Assert.True(exocentric.Disabled);
    }

    [Fact]
    public void BuildRejectsAnAdHocProhibitionAndAnUnrelatedObjectAsTargets()
    {
        var prohibition = _cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition));
        var prohibitionError = Assert.Throws<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(prohibition), false, true)));
        Assert.Contains("is not a compound rule", prohibitionError.Message, StringComparison.Ordinal);

        var entryError = Assert.Throws<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(CanonicalId.FromGuid(_seed.FirstEntryId), false, true)));
        Assert.Contains("is not a compound rule", entryError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRefusesAStalePreconditionWithoutChangingTheProject()
    {
        var rule = CreateEndocentricRule(disabled: false);

        var error = Assert.Throws<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(rule), ExpectedDisabled: true, Disabled: true)));

        Assert.Contains("the intent expected Disabled=True", error.Message, StringComparison.Ordinal);
        Assert.False(rule.Disabled);
    }

    [Fact]
    public void DryRunKeepsTheSavedProjectUnchangedAndApplyReadsBackTheAuthoredValue()
    {
        var rule = CreateEndocentricRule(disabled: false);
        var proposal = Proposal(new EditCompoundRuleIntent(Id(rule), false, true));

        var dryRun = ScratchDryRun.Of(_cache, proposal);

        Assert.False(rule.Disabled);
        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoCompoundRuleDisabled, effect.Field);
        Assert.Equal("false", effect.Before[BooleanFieldAlternatives.Key]);

        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.False(receipt.AlreadyApplied);
        Assert.True(rule.Disabled);
        Assert.Equal("true", Assert.Single(receipt.ActualEffects).After[BooleanFieldAlternatives.Key]);
    }

    [Fact]
    public void ApplyFailureAfterTheDisabledWriteRollsBackTheWholeProposal()
    {
        var rule = CreateEndocentricRule(disabled: false);
        var proposal = Proposal(new EditCompoundRuleIntent(Id(rule), false, true));
        var anchor = new BoundDryRunAnchor(IntentDigest.Compute(proposal),
            FootprintProbe.ComputeCurrentFootprintDigest(_cache, proposal),
            "sha256:" + new string('0', 64), "test", "test", SnapshotFields.ProjectionVersion, "20260101T000000Z");

        Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(_cache, proposal, anchor,
            "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person, (_, _) => throw new InvalidOperationException("stop after the field write")));

        Assert.False(rule.Disabled);
        Assert.Empty(ProjectAppliedLog.ReadAll(_cache));
    }

    [Fact]
    public void FeaturesAreSetReplacedAndClearedOnEachMemberAndTheClassSetAndCleared()
    {
        var rule = CreateAuthoredRule(out var noun, out var first, out var second, out var nounClass);

        Apply(Build(rule, left: [Id(first)], right: [Id(second)], resultClass: Id(nounClass)));
        Assert.Equal(first.Guid, Assert.Single(rule.LeftMsaOA.ProdRestrictRC).Guid);
        Assert.Equal(second.Guid, Assert.Single(rule.RightMsaOA.ProdRestrictRC).Guid);
        Assert.Equal(nounClass.Guid, rule.OverridingMsaOA.InflectionClassRA.Guid);

        Apply(Build(rule, left: [Id(second)]));
        Assert.Equal(second.Guid, Assert.Single(rule.LeftMsaOA.ProdRestrictRC).Guid);
        Assert.Single(rule.RightMsaOA.ProdRestrictRC);

        Assert.Empty(Build(rule, left: [Id(second)], resultClass: Id(nounClass)));
        Apply(Build(rule, left: [], right: [], clearClass: true));
        Assert.Empty(rule.LeftMsaOA.ProdRestrictRC);
        Assert.Empty(rule.RightMsaOA.ProdRestrictRC);
        Assert.Null(rule.OverridingMsaOA.InflectionClassRA);
        Assert.NotNull(noun);
    }

    [Fact]
    public void AnExocentricRuleTakesAResultClassOnItsResultAnalysis()
    {
        var rule = CreateAuthoredExocentricRule(out var verbClass);
        Apply(Build(rule, resultClass: Id(verbClass)));
        Assert.Equal(verbClass.Guid, rule.ToMsaOA.InflectionClassRA.Guid);
    }

    [Fact]
    public void AnUnknownFeatureAndAnUnknownOrForeignClassAreRefusedWithTheCreateCodes()
    {
        var rule = CreateAuthoredRule(out var noun, out var first, out _, out _);
        var verb = NewCategory("Verb");
        var verbClass = NewClass(verb, "Class V");
        Assert.Equal(RefusalCodes.CompoundRuleInvalidExceptionFeature,
            Code(() => Build(rule, left: [Id(noun)])));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidExceptionFeature,
            Code(() => Build(rule, right: [CanonicalId.Mint()])));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidInflectionClass,
            Code(() => Build(rule, resultClass: Id(first))));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidInflectionClass,
            Code(() => Build(rule, resultClass: Id(verbClass))));
    }

    [Fact]
    public void ParsingRequiresAChangeAndKeepsTheDisabledPairTogether()
    {
        string Json(object value) => JsonSerializer.Serialize(value);
        EditCompoundRuleIntent Parse(object value) =>
            EditCompoundRuleIntentParser.Parse(JsonDocument.Parse(Json(value)).RootElement);
        var target = CanonicalId.Mint().Value;
        var feature = CanonicalId.Mint().Value;
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => Parse(new { target }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => Parse(new { target, disabled = true }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => Parse(new
            { target, resultInflectionClass = feature, clearResultInflectionClass = true }));
        Assert.Empty(Parse(new { target, leftExceptionFeatures = Array.Empty<string>() }).LeftExceptionFeatures!);
        var both = Parse(new { target, expectedDisabled = false, disabled = true, rightExceptionFeatures = new[] { feature } });
        Assert.True(both.Disabled);
        Assert.Single(both.RightExceptionFeatures!);
    }

    private IReadOnlyList<OperationEnvelope> Build(IMoCompoundRule rule, IReadOnlyList<CanonicalId>? left = null,
        IReadOnlyList<CanonicalId>? right = null, CanonicalId? resultClass = null, bool clearClass = false) =>
        EditCompoundRuleComposer.Build(_cache, new EditCompoundRuleIntent(Id(rule), null, null, left, right, resultClass, clearClass));

    private void Apply(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
        ProposalApplier.Apply(_cache, proposal, ScratchDryRun.Of(_cache, proposal).Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    private static string Code(Action action) => Assert.ThrowsAny<SIL.Motif.Runner.Execution.ProposalRefusalException>(action).Code;

    private IPartOfSpeech NewCategory(string name)
    {
        IPartOfSpeech pos = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            pos = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return pos;
    }

    private IMoInflClass NewClass(IPartOfSpeech category, string name)
    {
        IMoInflClass inflectionClass = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            inflectionClass = _cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            category.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return inflectionClass;
    }

    private IMoEndoCompound CreateAuthoredRule(out IPartOfSpeech noun, out ICmPossibility first, out ICmPossibility second,
        out IMoInflClass nounClass)
    {
        noun = NewCategory("Noun");
        var made = new List<ICmPossibility>();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var morphology = _cache.LangProject.MorphologicalDataOA;
            morphology.ProdRestrictOA ??= _cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            foreach (var name in new[] { "Compoundable", "Other" })
            {
                var feature = _cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                morphology.ProdRestrictOA.PossibilitiesOS.Add(feature);
                feature.Name.set_String(_cache.DefaultAnalWs, name);
                made.Add(feature);
            }
        });
        (first, second) = (made[0], made[1]);
        nounClass = NewClass(noun, "Class A");
        Apply(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Endocentric, null, Id(noun), Id(noun), true, null)));
        return (IMoEndoCompound)_cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Last();
    }

    private IMoExoCompound CreateAuthoredExocentricRule(out IMoInflClass verbClass)
    {
        var verb = NewCategory("Verb");
        verbClass = NewClass(verb, "Class V");
        Apply(AuthorCompoundRuleComposer.Build(_cache,
            new(CompoundRulePayload.Exocentric, null, Id(verb), Id(verb), true, Id(verb))));
        return (IMoExoCompound)_cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Last();
    }

    private IMoEndoCompound CreateEndocentricRule(bool disabled)
    {
        var rule = _cache.ServiceLocator.GetInstance<IMoEndoCompoundFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            _cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Disabled = disabled;
        });
        return rule;
    }

    [Fact]
    public void BeforeCompoundingFlagsStageOneParserSettingWriteEachAndApplyStoresThemKeyedByTheRule()
    {
        var rule = CreateEndocentricRule(disabled: false);
        var other = Guid.NewGuid();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => _cache.LangProject.MorphologicalDataOA.ParserParameters =
            $"<ParserParameters><CompoundRules><CompoundRule guid=\"{other}\" maxApps=\"2\"/></CompoundRules><HC><Strata>a b</Strata></HC></ParserParameters>");

        var operations = EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(rule), null, null, InflectBeforeCompounding: true, DeriveBeforeCompounding: true));

        Assert.Equal([MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetInflect, MoMorphDataCompoundRuleBeforeCompoundingOperationKinds.SetDerive],
            operations.Select(operation => operation.Kind));
        Assert.All(operations, operation => Assert.Equal(CanonicalId.FromGuid(_cache.LangProject.MorphologicalDataOA.Guid), operation.Target));
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);
        var before = _cache.LangProject.MorphologicalDataOA.ParserParameters;
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(before, _cache.LangProject.MorphologicalDataOA.ParserParameters);

        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "compound-flags-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var parameters = _cache.LangProject.MorphologicalDataOA.ParserParameters;
        Assert.True(CompoundRuleBeforeCompoundingParserParameters.Read(parameters, rule.Guid, BeforeCompoundingOption.InflectBeforeCompounding));
        Assert.True(CompoundRuleBeforeCompoundingParserParameters.Read(parameters, rule.Guid, BeforeCompoundingOption.DeriveBeforeCompounding));
        Assert.False(CompoundRuleBeforeCompoundingParserParameters.Read(parameters, other, BeforeCompoundingOption.InflectBeforeCompounding));
        var root = System.Xml.Linq.XElement.Parse(parameters);
        Assert.Equal("a b", root.Element("HC")!.Element("Strata")!.Value);
        Assert.Equal("2", root.Element("CompoundRules")!.Elements("CompoundRule").Single(item => item.Attribute("guid")!.Value == other.ToString()).Attribute("maxApps")!.Value);

        Assert.Empty(EditCompoundRuleComposer.Build(_cache, new EditCompoundRuleIntent(Id(rule), null, null, InflectBeforeCompounding: true)));
        var clear = EditCompoundRuleComposer.Build(_cache, new EditCompoundRuleIntent(Id(rule), null, null, InflectBeforeCompounding: false));
        ProposalApplier.Apply(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, clear),
            ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, clear)).Anchor, "compound-flags-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        parameters = _cache.LangProject.MorphologicalDataOA.ParserParameters;
        Assert.False(CompoundRuleBeforeCompoundingParserParameters.Read(parameters, rule.Guid, BeforeCompoundingOption.InflectBeforeCompounding));
        Assert.True(CompoundRuleBeforeCompoundingParserParameters.Read(parameters, rule.Guid, BeforeCompoundingOption.DeriveBeforeCompounding));
    }

    [Fact]
    public void ClearingTheLastOptionRemovesTheRulesElementAndAnEmptyCompoundRulesGroupButKeepsAMaxAppsEntry()
    {
        var rule = Guid.NewGuid();
        var withOptions = CompoundRuleBeforeCompoundingParserParameters.Write(
            "<ParserParameters><HC /></ParserParameters>", rule, BeforeCompoundingOption.DeriveBeforeCompounding, true);
        Assert.Contains("deriveBeforeCompounding=\"true\"", withOptions, StringComparison.Ordinal);

        var cleared = CompoundRuleBeforeCompoundingParserParameters.Write(withOptions, rule, BeforeCompoundingOption.DeriveBeforeCompounding, false);
        Assert.DoesNotContain("CompoundRules", cleared, StringComparison.Ordinal);

        var withMaxApps = $"<ParserParameters><CompoundRules><CompoundRule guid=\"{rule}\" maxApps=\"2\" inflectBeforeCompounding=\"true\" /></CompoundRules></ParserParameters>";
        var kept = CompoundRuleBeforeCompoundingParserParameters.Write(withMaxApps, rule, BeforeCompoundingOption.InflectBeforeCompounding, false);
        Assert.Contains("maxApps=\"2\"", kept, StringComparison.Ordinal);
        Assert.DoesNotContain("inflectBeforeCompounding", kept, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => CompoundRuleBeforeCompoundingParserParameters.Read(
            $"<ParserParameters><CompoundRules><CompoundRule guid=\"{rule}\" deriveBeforeCompounding=\"maybe\" /></CompoundRules></ParserParameters>",
            rule, BeforeCompoundingOption.DeriveBeforeCompounding));
    }

    [Fact]
    public void ACreatedCompoundRuleElementLoadsThroughTheFieldWorksShapedReaderAndClearsToNothing()
    {
        var rule = Guid.NewGuid();
        var written = CompoundRuleBeforeCompoundingParserParameters.Write(
            "<ParserParameters><HC /></ParserParameters>", rule, BeforeCompoundingOption.InflectBeforeCompounding, true);

        // HCLoader.cs: Int32.Parse(cRule.Attribute("maxApps").Value) for every CompoundRules child.
        var lookup = new Dictionary<string, int>();
        foreach (var element in System.Xml.Linq.XElement.Parse(written).Element("CompoundRules")!.Elements())
            lookup[element.Attribute("guid")!.Value] = int.Parse(element.Attribute("maxApps")!.Value);
        Assert.Equal(1, lookup[rule.ToString()]);

        var both = CompoundRuleBeforeCompoundingParserParameters.Write(written, rule, BeforeCompoundingOption.DeriveBeforeCompounding, true);
        var held = System.Xml.Linq.XElement.Parse(both).Element("CompoundRules")!.Elements().Single();
        Assert.Equal("1", held.Attribute("maxApps")!.Value);

        var cleared = CompoundRuleBeforeCompoundingParserParameters.Write(
            CompoundRuleBeforeCompoundingParserParameters.Write(both, rule, BeforeCompoundingOption.InflectBeforeCompounding, false),
            rule, BeforeCompoundingOption.DeriveBeforeCompounding, false);
        Assert.DoesNotContain("CompoundRules", cleared, StringComparison.Ordinal);
    }

    [Fact]
    public void AnElementWithoutMaxAppsGainsItWhenAnOptionIsTurnedOn()
    {
        var rule = Guid.NewGuid();
        var written = CompoundRuleBeforeCompoundingParserParameters.Write(
            $"<ParserParameters><CompoundRules><CompoundRule guid=\"{rule}\" inflectBeforeCompounding=\"true\" /></CompoundRules></ParserParameters>",
            rule, BeforeCompoundingOption.InflectBeforeCompounding, true);
        Assert.Contains("maxApps=\"1\"", written, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("True")]
    [InlineData(" true")]
    public void OnlyTheExactTextTrueTurnsAnOptionOnAsPanGlossReadsIt(string text)
    {
        var rule = Guid.NewGuid();
        Assert.Throws<FormatException>(() => CompoundRuleBeforeCompoundingParserParameters.Read(
            $"<ParserParameters><CompoundRules><CompoundRule guid=\"{rule}\" deriveBeforeCompounding=\"{text}\" /></CompoundRules></ParserParameters>",
            rule, BeforeCompoundingOption.DeriveBeforeCompounding));
    }

    [Fact]
    public void BeforeCompoundingFlagsRefuseAnUnparsableValueInTheProjectAndTheIntentParserTakesBooleansOnly()
    {
        var rule = CreateEndocentricRule(disabled: false);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => _cache.LangProject.MorphologicalDataOA.ParserParameters =
            $"<ParserParameters><CompoundRules><CompoundRule guid=\"{rule.Guid}\" inflectBeforeCompounding=\"maybe\" /></CompoundRules></ParserParameters>");
        var error = Assert.Throws<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache,
            new EditCompoundRuleIntent(Id(rule), null, null, InflectBeforeCompounding: true)));
        Assert.Contains("inflectBeforeCompounding", error.Message, StringComparison.Ordinal);

        var parsed = EditCompoundRuleIntentParser.Parse(JsonDocument.Parse(
            $"{{\"target\":\"{Id(rule).Value}\",\"deriveBeforeCompounding\":true}}").RootElement);
        Assert.True(parsed.DeriveBeforeCompounding);
        Assert.Null(parsed.InflectBeforeCompounding);
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(() => EditCompoundRuleIntentParser.Parse(JsonDocument.Parse(
            $"{{\"target\":\"{Id(rule).Value}\",\"deriveBeforeCompounding\":\"yes\"}}").RootElement));
    }

    private IMoExoCompound CreateExocentricRule(bool disabled)
    {
        var rule = _cache.ServiceLocator.GetInstance<IMoExoCompoundFactory>().Create();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            _cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(rule);
            rule.Disabled = disabled;
        });
        return rule;
    }

    private Proposal Proposal(EditCompoundRuleIntent intent)
    {
        var operations = EditCompoundRuleComposer.Build(_cache, intent);
        return new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            operations);
    }

    private static void AssertDisabledWrite(OperationEnvelope operation, Guid target, bool disabled)
    {
        Assert.Equal(MoCompoundRuleDisabledOperationKinds.SetDisabled, operation.Kind);
        Assert.Equal(CanonicalId.FromGuid(target), operation.Target);
        Assert.Empty(operation.DependsOn);
        Assert.Equal(disabled, MoCompoundRuleDisabledSetPayload.Parse(operation.After!.Value));
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);
}
