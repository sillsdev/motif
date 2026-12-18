using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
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

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class SetActiveParserComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void ProjectWithNoActiveParserElementRunsXAmpleAndGainsOneKeepingEveryOtherElement()
    {
        SetParameters("<ParserParameters><HC><Strata /></HC><XAmple><MaxAnalysesToReturn>10</MaxAnalysesToReturn></XAmple></ParserParameters>");
        Assert.Equal("XAmple", _cache.LangProject.MorphologicalDataOA.ActiveParser);

        var xml = ApplyIntent(null, "HC");

        var root = XElement.Parse(xml);
        Assert.Equal("HC", root.Element("ActiveParser")!.Value);
        Assert.Equal(["HC", "XAmple", "ActiveParser"], root.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal("HC", _cache.LangProject.MorphologicalDataOA.ActiveParser);
    }

    [Fact]
    public void BlankParserParametersBecomeAnActiveParserElementLibLcmReadsBack()
    {
        SetParameters("");

        ApplyIntent("XAmple", "HC");

        Assert.Equal("<ParserParameters><ActiveParser>HC</ActiveParser></ParserParameters>",
            _cache.LangProject.MorphologicalDataOA.ParserParameters);
        Assert.Equal("HC", _cache.LangProject.MorphologicalDataOA.ActiveParser);
    }

    [Fact]
    public void ExistingElementIsUpdatedInPlaceAndSettingTheHeldValueChangesNothing()
    {
        SetParameters("<ParserParameters>\n  <ActiveParser>HC</ActiveParser>\n  <HC />\n</ParserParameters>");

        var same = ApplyIntent("HC", "HC");
        Assert.Equal("<ParserParameters>\n  <ActiveParser>HC</ActiveParser>\n  <HC />\n</ParserParameters>", same);

        var back = ApplyIntent("HC", "XAmple");
        Assert.Equal("<ParserParameters>\n  <ActiveParser>XAmple</ActiveParser>\n  <HC />\n</ParserParameters>", back);
        Assert.Equal("XAmple", _cache.LangProject.MorphologicalDataOA.ActiveParser);
    }

    [Fact]
    public void AnOmittedExpectedParserTakesTheProjectsAndAGivenOneStillGuards()
    {
        SetParameters("<ParserParameters/>");
        var parsed = SetActiveParserIntentParser.Parse(JsonDocument.Parse("{\"activeParser\":\"HC\"}").RootElement);
        Assert.Null(parsed.ExpectedActiveParser);
        Assert.Single(SetActiveParserComposer.Build(_cache, parsed));

        var stale = Assert.Throws<InvalidOperationException>(() =>
            SetActiveParserComposer.Build(_cache, parsed with { ExpectedActiveParser = "HC" }));
        Assert.Contains("ActiveParser=XAmple", stale.Message, StringComparison.Ordinal);
        Assert.Equal("<ParserParameters/>", _cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    [Fact]
    public void MalformedXmlIsRefusedWithoutChangingTheProject()
    {
        SetParameters("<ParserParameters>");

        var malformed = Assert.Throws<InvalidOperationException>(() => SetActiveParserComposer.Build(_cache, new(null, "HC")));

        Assert.Contains("not well-formed", malformed.Message, StringComparison.Ordinal);
        Assert.Equal("<ParserParameters>", _cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    [Theory]
    [InlineData("{\"activeParser\":\"Other\"}")]
    [InlineData("{\"activeParser\":true}")]
    [InlineData("{}")]
    [InlineData("{\"expectedActiveParser\":\"hc\",\"activeParser\":\"HC\"}")]
    [InlineData("{\"activeParser\":\"HC\",\"extra\":1}")]
    public void TheIntentIsClosedToXAmpleAndHcOnly(string json) =>
        Assert.ThrowsAny<Exception>(() => SetActiveParserIntentParser.Parse(JsonDocument.Parse(json).RootElement));

    [Fact]
    public void ComposerAuthorsOneOperationThenDryRunAndApplyChangeTheProject()
    {
        SetParameters("<ParserParameters><HC><Strata /></HC></ParserParameters>");
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            SetActiveParserComposer.Build(_cache, new("XAmple", "HC")));
        var operation = Assert.Single(proposal.Operations);
        Assert.Equal(MoMorphDataActiveParserOperationKinds.Set, operation.Kind);
        Assert.False(string.IsNullOrWhiteSpace(operation.Rationale));
        Assert.Equal(CanonicalId.FromGuid(_cache.LangProject.MorphologicalDataOA.Guid), operation.Target);

        var dryRun = ScratchDryRun.Of(_cache, proposal);

        Assert.Equal("XAmple", _cache.LangProject.MorphologicalDataOA.ActiveParser);
        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoMorphDataActiveParser, effect.Field);
        Assert.Equal("XAmple", effect.Before["value"]);
        Assert.Equal("HC", effect.After["value"]);

        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.False(receipt.AlreadyApplied);
        Assert.Equal("HC", _cache.LangProject.MorphologicalDataOA.ActiveParser);
        Assert.Contains("<Strata />", _cache.LangProject.MorphologicalDataOA.ParserParameters, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOperationPayloadNamingAnUnknownParserIsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            MoMorphDataActiveParserPayload.Parse(JsonDocument.Parse("{\"value\":\"Other\"}").RootElement));

    private void SetParameters(string xml) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.ParserParameters = xml);

    private string ApplyIntent(string? expected, string desired)
    {
        SoundSystemComposerTests.Execute(_cache, SetActiveParserComposer.Build(_cache, new(expected, desired)));
        return _cache.LangProject.MorphologicalDataOA.ParserParameters;
    }
}
