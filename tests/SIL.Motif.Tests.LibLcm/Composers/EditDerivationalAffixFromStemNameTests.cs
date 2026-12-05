using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Selecting a named stem allomorph from a derivational affix through its grammatical info (FromStemName).</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class EditDerivationalAffixFromStemNameTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _verb;

    public EditDerivationalAffixFromStemNameTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _verb = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void TheStemNameIsSetReplacedAndClearedOnTheDerivationalInfoAndARepeatIsANoOp()
    {
        var (_, msa) = DerivationalPrefix("pag");
        var first = AddStemName(_verb, "V Imprt.Du1 stem");
        var second = AddStemName(_verb, "V Imprt.Pl1 stem");

        var set = Assert.Single(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: first)));
        Assert.Equal(MoDerivAffMsaFromStemNameOperationKinds.SetFromStemName, set.Kind);
        ApplyOps(_cache, [set]);
        Assert.Equal(first.ToGuid(), Get<IMoDerivAffMsa>(_cache, msa).FromStemNameRA!.Guid);
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: first)));

        ApplyOps(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: second)));
        Assert.Equal(second.ToGuid(), Get<IMoDerivAffMsa>(_cache, msa).FromStemNameRA!.Guid);

        var clear = Assert.Single(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ClearFromStemName: true)));
        Assert.Equal(MoDerivAffMsaFromStemNameOperationKinds.ClearFromStemName, clear.Kind);
        ApplyOps(_cache, [clear]);
        Assert.Null(Get<IMoDerivAffMsa>(_cache, msa).FromStemNameRA);
        Assert.Empty(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ClearFromStemName: true)));
    }

    [Fact]
    public void ADryRunShowsTheFromStemNameBeforeAndAfter()
    {
        var (_, msa) = DerivationalPrefix("pag");
        var first = AddStemName(_verb, "V Imprt.Du1 stem");
        var second = AddStemName(_verb, "V Imprt.Pl1 stem");
        ApplyOps(_cache, EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: first)));

        var replace = ScratchDryRun.Of(_cache, Proposal(
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: second))));
        var effect = Assert.Single(replace.ExpectedEffects, item => item.Field == SnapshotFields.MoDerivAffMsaFromStemName);
        Assert.Equal(msa.Value, effect.CanonicalId.Value);
        Assert.Equal(first.Value, Assert.Single(effect.Before.Values));
        Assert.Equal(second.Value, Assert.Single(effect.After.Values));

        var clear = ScratchDryRun.Of(_cache, Proposal(
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, ClearFromStemName: true))));
        var cleared = Assert.Single(clear.ExpectedEffects, item => item.Field == SnapshotFields.MoDerivAffMsaFromStemName);
        Assert.Equal(first.Value, Assert.Single(cleared.Before.Values));
        Assert.Empty(cleared.After);
    }

    [Fact]
    public void AStemNameOfAnotherCategoryIsRefusedWithTheListingStep()
    {
        var (_, msa) = DerivationalPrefix("pag");
        var foreign = AddStemName(AddCategory(_cache, "Particle"), "P stem");

        var refusal = Refusal(() => EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: foreign)));

        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, refusal.Code);
        Assert.Equal(foreign.Value, refusal.Facts["stemName"]);
        Assert.Equal(_verb.Value, refusal.Facts["fromCategory"]);
        Assert.Contains("class is stem_name", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("class is stem_name", RefusalNextText(refusal), StringComparison.Ordinal);
    }

    [Fact]
    public void AStemNameOfTheToCategoryIsRefusedBecauseOnlyTheFromCategoryCounts()
    {
        var (_, msa) = DerivationalPrefix("pag");
        var onTo = AddStemName(_derived, "A stem");

        var refusal = Refusal(() => EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: onTo)));

        Assert.Equal(RefusalCodes.InflectionStemNameWrongCategory, refusal.Code);
    }

    [Fact]
    public void AStemNameOfAnAncestorOfTheFromCategoryIsAccepted()
    {
        var child = AddChildCategory(_verb, "Aux verb");
        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent("pag", Vern(_cache),
            MorphType(SIL.LCModel.MoMorphTypeTags.kguidMorphPrefix), "pag", Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, child, _verb))));
        var msa = Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var inherited = AddStemName(_verb, "V stem");

        Assert.Single(EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: inherited)));
    }

    [Fact]
    public void AnUnknownIdOrAnObjectThatIsNotAStemNameIsRefusedWithTheListingStep()
    {
        var (_, msa) = DerivationalPrefix("pag");

        var missing = Refusal(() => EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(msa, FromStemName: CanonicalId.Mint())));
        var notAName = Refusal(() => EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: _verb)));

        Assert.Equal(RefusalCodes.InflectionUnknownStemName, missing.Code);
        Assert.Equal(RefusalCodes.InflectionUnknownStemName, notAName.Code);
        Assert.Contains("class is stem_name", RefusalNextText(missing), StringComparison.Ordinal);
    }

    [Fact]
    public void AnInflectionalInfoAndAnInfoWithoutAFromCategoryAreRefused()
    {
        var (_, inflectional, _) = AddInflectionalPrefix(_cache, "ku", _verb);
        var name = AddStemName(_verb, "V stem");
        var (_, msa) = DerivationalPrefix("pag");
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => Get<IMoDerivAffMsa>(_cache, msa).FromPartOfSpeechRA = null);

        Assert.Contains("not the derivational grammatical info", Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(inflectional, FromStemName: name))).Message);
        Assert.Contains("no From category", Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache, new(msa, FromStemName: name))).Message);
    }

    [Fact]
    public void ClearAndSetTogetherAreRefusedAndTheParserReadsTheClosedFields()
    {
        var (_, msa) = DerivationalPrefix("pag");
        var name = AddStemName(_verb, "V stem");

        Assert.Contains("not both", Assert.Throws<InvalidOperationException>(() =>
            EditDerivationalAffixRestrictionComposer.Build(_cache,
                new(msa, FromStemName: name, ClearFromStemName: true))).Message);
        using var set = JsonDocument.Parse($$"""{"msa":"{{msa.Value}}","fromStemName":"{{name.Value}}"}""");
        Assert.Equal(name, EditDerivationalAffixRestrictionIntentParser.Parse(set.RootElement).FromStemName);
        using var clear = JsonDocument.Parse($$"""{"msa":"{{msa.Value}}","clearFromStemName":true}""");
        Assert.True(EditDerivationalAffixRestrictionIntentParser.Parse(clear.RootElement).ClearFromStemName);
        using var both = JsonDocument.Parse(
            $$"""{"msa":"{{msa.Value}}","fromStemName":"{{name.Value}}","clearFromStemName":true}""");
        Assert.Throws<ContractParseException>(() => EditDerivationalAffixRestrictionIntentParser.Parse(both.RootElement));
        using var falseClear = JsonDocument.Parse($$"""{"msa":"{{msa.Value}}","clearFromStemName":false}""");
        Assert.Throws<ContractParseException>(() => EditDerivationalAffixRestrictionIntentParser.Parse(falseClear.RootElement));
    }

    [Fact]
    public void TheStemNameApplyToEveryAffixInAlsoMsas()
    {
        var (_, first) = DerivationalPrefix("pag");
        var (_, second) = DerivationalPrefix("mag");
        var name = AddStemName(_verb, "V stem");

        var operations = EditDerivationalAffixRestrictionComposer.Build(_cache,
            new(first, FromStemName: name, AlsoMsas: [second]));

        Assert.Equal([first, second], operations.Select(item => item.Target!.Value).ToArray());
    }

    private CanonicalId _derived;

    private (CanonicalId Entry, CanonicalId Msa) DerivationalPrefix(string form)
    {
        _derived = AddCategory(_cache, "Adjective");
        var proposal = ApplyOps(_cache, AuthorLexicalEntryComposer.Build(_cache, new AuthorLexicalEntryIntent(form, Vern(_cache),
            MorphType(SIL.LCModel.MoMorphTypeTags.kguidMorphPrefix), form, Anal(_cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, _verb, _derived))));
        return (Created(proposal, LexDbEntriesOperationKinds.Create),
            Created(proposal, LexEntryMorphoSyntaxAnalysesOperationKinds.Create));
    }

    private CanonicalId AddStemName(CanonicalId category, string name)
    {
        IMoStemName created = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            created = _cache.ServiceLocator.GetInstance<IMoStemNameFactory>().Create();
            Get<IPartOfSpeech>(_cache, category).StemNamesOC.Add(created);
            created.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return Id(created);
    }

    private CanonicalId AddChildCategory(CanonicalId parent, string name)
    {
        IPartOfSpeech created = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            created = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            Get<IPartOfSpeech>(_cache, parent).SubPossibilitiesOS.Add(created);
            created.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return Id(created);
    }

    private static ProposalRefusalException Refusal(Action build) => Assert.IsAssignableFrom<ProposalRefusalException>(
        Assert.ThrowsAny<Exception>(build));

    /// <summary>The Help sentence a refusal's next opens with; its code needs a step too.</summary>
    private static string RefusalNextText(ProposalRefusalException refusal)
    {
        var spec = RefusalCatalog.Specs[refusal.Code];
        Assert.NotNull(spec.Next);
        return SIL.Motif.Help.HelpCatalog.Load().RefusalWhy(refusal.Code)!;
    }
}
