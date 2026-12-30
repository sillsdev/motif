using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SetDelReappsComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Other = "<ParserParameters><XAmple><MaxRoots>2</MaxRoots></XAmple>" +
        "<HC a=\"1\"><NotOnClitics>false</NotOnClitics><Strata /></HC><CompoundRules><CompoundRule guid=\"g\" maxApps=\"2\" /></CompoundRules></ParserParameters>";

    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void AnAbsentElementIsAddedToHcAndEveryOtherSettingIsKept()
    {
        SetParameters(Other);

        var xml = Apply(new(2, CheckExpected: true, ExpectedDelReapps: null));

        Assert.Equal(Other.Replace("<Strata />", "<Strata /><DelReapps>2</DelReapps>", StringComparison.Ordinal), xml);
        Assert.Equal(2, DelReappsParserParameters.Read(xml));
    }

    [Fact]
    public void AnExistingElementIsUpdatedInPlaceAndTheSameValueChangesNothing()
    {
        const string original = "<ParserParameters><HC><DelReapps>1</DelReapps><Strata /></HC></ParserParameters>";
        SetParameters(original);

        var xml = Apply(new(3, CheckExpected: true, ExpectedDelReapps: 1));

        Assert.Equal(original.Replace(">1<", ">3<", StringComparison.Ordinal), xml);
        Assert.Empty(SetDelReappsComposer.Build(_cache, new(3, CheckExpected: true, ExpectedDelReapps: 3)));
    }

    [Fact]
    public void TheParsersDefaultZeroStagesNothingWhenNoCountIsStored()
    {
        SetParameters("<ParserParameters/>");

        Assert.Empty(SetDelReappsComposer.Build(_cache, new(0)));
    }

    [Fact]
    public void BrokenParserSettingsAreRefusedInPlainWords()
    {
        SetParameters("<ParserParameters><HC>");

        var refusal = Assert.Throws<InvalidOperationException>(() => SetDelReappsComposer.Build(_cache, new(2)));

        Assert.Contains("not well-formed XML, so nothing was staged", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Repair them in FieldWorks", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<ParserParameters/>")]
    public void SettingsWithNoHcElementGainOne(string original)
    {
        SetParameters(original);

        var root = XElement.Parse(Apply(new(2)));

        Assert.Equal("2", root.Element("HC")!.Element("DelReapps")!.Value);
    }

    [Theory]
    [InlineData("{\"delReapps\":2}", false, null)]
    [InlineData("{\"expectedDelReapps\":null,\"delReapps\":2}", true, null)]
    [InlineData("{\"expectedDelReapps\":0,\"delReapps\":2}", true, 0)]
    public void TheIntentTellsAnOmittedExpectedValueFromNull(string json, bool check, int? expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(new SetDelReappsIntent(2, check, expected), SetDelReappsIntentParser.Parse(document.RootElement));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    [InlineData(11)]
    public void ACountOutsideRangeIsRefused(int count)
    {
        var refusal = Assert.Throws<DelReappsRefusal>(() => SetDelReappsComposer.Build(_cache, new(count)));

        Assert.Equal(RefusalCodes.DelReappsInvalidCount, refusal.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void TheEndsOfTheRangeAreAccepted(int count)
    {
        SetParameters("<ParserParameters><HC><DelReapps>5</DelReapps></HC></ParserParameters>");

        Assert.Single(SetDelReappsComposer.Build(_cache, new(count)));
    }

    [Fact]
    public void AStaleExpectedValueIsRefusedWithoutChangingTheProject()
    {
        const string original = "<ParserParameters><HC><DelReapps>4</DelReapps></HC></ParserParameters>";
        SetParameters(original);

        foreach (var expected in new int?[] { null, 2 })
        {
            var refusal = Assert.Throws<DelReappsRefusal>(() => SetDelReappsComposer.Build(_cache, new(3, true, expected)));
            Assert.Equal(RefusalCodes.DelReappsStale, refusal.Code);
        }
        Assert.Equal(original, _cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    [Fact]
    public void TheDryRunShowsBothValuesAndApplyThenUndoRestoresTheSettings()
    {
        SetParameters(Other);
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            SetDelReappsComposer.Build(_cache, new(2)));

        var dryRun = ScratchDryRun.Of(_cache, proposal);

        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoMorphDataDelReapps, effect.Field);
        Assert.Empty(effect.Before);
        Assert.Equal("2", effect.After["delReapps"]);
        Assert.Equal(Other, _cache.LangProject.MorphologicalDataOA.ParserParameters);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal(2, DelReappsParserParameters.Read(_cache.LangProject.MorphologicalDataOA.ParserParameters));

        _cache.ActionHandlerAccessor.Undo();

        Assert.Equal(Other, _cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    private void SetParameters(string xml) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.ParserParameters = xml);

    private string Apply(SetDelReappsIntent intent)
    {
        SoundSystemComposerTests.Execute(_cache, SetDelReappsComposer.Build(_cache, intent));
        return _cache.LangProject.MorphologicalDataOA.ParserParameters;
    }
}
