using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class SetMaxRootsComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Other = "<ParserParameters><XAmple><MaxRoots>2</MaxRoots></XAmple>" +
        "<HC a=\"1\"><NotOnClitics>false</NotOnClitics><Strata /></HC><CompoundRules><CompoundRule guid=\"g\" maxApps=\"2\" /></CompoundRules></ParserParameters>";

    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void AnAbsentElementIsAddedToHcAndEveryOtherSettingIncludingXAmpleIsKept()
    {
        SetParameters(Other);

        var xml = Apply(new(3, CheckExpected: true, ExpectedMaxRoots: null));

        Assert.Equal(Other.Replace("<Strata />", "<Strata /><MaxRoots>3</MaxRoots>", StringComparison.Ordinal), xml);
    }

    [Fact]
    public void AnExistingElementIsUpdatedInPlaceAndTheSameValueChangesNothing()
    {
        const string original = "<ParserParameters><HC><MaxRoots>2</MaxRoots><Strata /></HC></ParserParameters>";
        SetParameters(original);

        var xml = Apply(new(4, CheckExpected: true, ExpectedMaxRoots: 2));

        Assert.Equal(original.Replace(">2<", ">4<", StringComparison.Ordinal), xml);
        Assert.Empty(SetMaxRootsComposer.Build(_cache, new(4, CheckExpected: true, ExpectedMaxRoots: 4)));
    }

    [Fact]
    public void TheParsersDefaultStagesNothingWhenNoCountIsStored()
    {
        SetParameters("<ParserParameters/>");

        Assert.Empty(SetMaxRootsComposer.Build(_cache, new(2)));
    }

    [Fact]
    public void BrokenParserSettingsAreRefusedInPlainWords()
    {
        SetParameters("<ParserParameters><HC>");

        var refusal = Assert.Throws<InvalidOperationException>(() => SetMaxRootsComposer.Build(_cache, new(3)));

        Assert.Contains("not well-formed XML, so nothing was staged", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Repair them in FieldWorks", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void TheDryRunWarnsOfParseCostAboveThreeStems(int count, bool warns)
    {
        SetParameters("<ParserParameters/>");
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            SetMaxRootsComposer.Build(_cache, new(count)));

        var dryRun = ScratchDryRun.Of(_cache, proposal);

        var warnings = dryRun.ExpectedEffects.Where(effect => effect.Field == ExpectedEffect.WarningField).ToArray();
        if (warns) Assert.Contains("Trial a few words first", Assert.Single(warnings).After["warning"], StringComparison.Ordinal);
        else Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<ParserParameters/>")]
    public void SettingsWithNoHcElementGainOne(string original)
    {
        SetParameters(original);

        var root = XElement.Parse(Apply(new(3)));

        Assert.Equal("3", root.Element("HC")!.Element("MaxRoots")!.Value);
    }

    [Theory]
    [InlineData("{\"maxRoots\":3}", false, null)]
    [InlineData("{\"expectedMaxRoots\":null,\"maxRoots\":3}", true, null)]
    [InlineData("{\"expectedMaxRoots\":2,\"maxRoots\":3}", true, 2)]
    public void TheIntentTellsAnOmittedExpectedValueFromNull(string json, bool check, int? expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(new SetMaxRootsIntent(3, check, expected), SetMaxRootsIntentParser.Parse(document.RootElement));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(11)]
    public void ACountOutsideFieldWorksRangeIsRefused(int count)
    {
        var refusal = Assert.Throws<MaxRootsRefusal>(() => SetMaxRootsComposer.Build(_cache, new(count)));

        Assert.Equal(RefusalCodes.MaxRootsInvalidCount, refusal.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void TheEndsOfTheRangeAreAccepted(int count)
    {
        SetParameters("<ParserParameters/>");

        Assert.Single(SetMaxRootsComposer.Build(_cache, new(count)));
    }

    [Fact]
    public void AStaleExpectedValueIsRefusedWithoutChangingTheProject()
    {
        const string original = "<ParserParameters><HC><MaxRoots>4</MaxRoots></HC></ParserParameters>";
        SetParameters(original);

        foreach (var expected in new int?[] { null, 2 })
        {
            var refusal = Assert.Throws<MaxRootsRefusal>(() => SetMaxRootsComposer.Build(_cache, new(3, true, expected)));
            Assert.Equal(RefusalCodes.MaxRootsStale, refusal.Code);
        }
        Assert.Equal(original, _cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    [Fact]
    public void TheDryRunShowsBothValuesAndApplyThenUndoRestoresTheSettings()
    {
        SetParameters(Other);
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            SetMaxRootsComposer.Build(_cache, new(3)));

        var dryRun = ScratchDryRun.Of(_cache, proposal);

        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoMorphDataMaxRoots, effect.Field);
        Assert.Empty(effect.Before);
        Assert.Equal("3", effect.After["maxRoots"]);
        Assert.Equal(Other, _cache.LangProject.MorphologicalDataOA.ParserParameters);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(3, MaxRootsParserParameters.Read(_cache.LangProject.MorphologicalDataOA.ParserParameters));

        _cache.ActionHandlerAccessor.Undo();

        Assert.Equal(Other, _cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    private void SetParameters(string xml) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.ParserParameters = xml);

    private string Apply(SetMaxRootsIntent intent)
    {
        SoundSystemComposerTests.Execute(_cache, SetMaxRootsComposer.Build(_cache, intent));
        return _cache.LangProject.MorphologicalDataOA.ParserParameters;
    }
}
