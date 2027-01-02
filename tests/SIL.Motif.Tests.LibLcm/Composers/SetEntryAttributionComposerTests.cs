using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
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

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SetEntryAttributionComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Tag = "lang-sme@9ba7be7 GPL-3.0";
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose() => _cache.Dispose();

    private ILexEntry First => _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
    private ILexEntry Second => _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);

    private SetEntryAttributionIntent Intent(string tag, string? ws, params ILexEntry[] entries) =>
        new(AttributionTag.Parse(tag, "test"), entries.Select(entry => new AttributedEntry(CanonicalId.FromGuid(entry.Guid))).ToArray(), ws);

    private string Bibliography(ILexEntry entry, string ws = "en") =>
        entry.Bibliography.get_String(_cache.WritingSystemFactory.GetWsFromStr(ws)).Text ?? string.Empty;

    private void Set(ILexEntry entry, string text, string ws = "en") =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            entry.Bibliography.set_String(_cache.WritingSystemFactory.GetWsFromStr(ws),
                TsStringUtils.MakeString(text, _cache.WritingSystemFactory.GetWsFromStr(ws))));

    private void Run(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, operations);
        var dry = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    [Fact]
    public void TheTagIsWrittenIntoAnEmptyBibliographyThroughDryRunAndApply()
    {
        var entry = First;
        Assert.Equal(string.Empty, Bibliography(entry));
        var operations = SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, entry, Second));

        Assert.Equal(2, operations.Count);
        Assert.All(operations, operation => Assert.Equal(AttributionOperationKinds.AppendToBibliography, operation.Kind));
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, operations);
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(string.Empty, Bibliography(entry));
        var effect = dry.ExpectedEffects.First(item => item.CanonicalId == CanonicalId.FromGuid(entry.Guid));
        Assert.Equal(SnapshotFields.LexEntryBibliography, effect.Field);
        Assert.Equal(Tag, effect.After["en"]);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal(Tag, Bibliography(entry));
        Assert.Equal(Tag, Bibliography(Second));
    }

    [Fact]
    public void TwoTagsForOneEntryAndTwoProjectNoticesAreAppliedInOrderFromOneProposal()
    {
        const string other = "apertium-sme@1b2c3d4 Public-Domain";
        var entry = First;
        var notice = SetProjectAttributionComposer.Build(_cache, new(AttributionTag.Parse(Tag, "test")));
        var second = SetProjectAttributionComposer.Build(_cache, new(AttributionTag.Parse(other, "test")));

        Run([.. SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, entry)),
            .. SetEntryAttributionComposer.Build(_cache, Intent(other, null, entry)), .. notice, .. second]);

        Assert.Equal(Tag + "; " + other, Bibliography(entry));
        var description = _cache.LangProject.Description.get_String(_cache.DefaultAnalWs).Text;
        Assert.EndsWith($"Attribution: {Tag}\u2028Attribution: {other}", description, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAppendStillConflictsWithItsOwnRepeatAndWithAReplacementOfTheSameField()
    {
        var append = Assert.Single(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
        var repeat = Assert.Single(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
        var replace = new OperationEnvelope(CanonicalId.Mint(), LexEntryBibliographyOperationKinds.SetBibliography,
            target: append.Target, after: System.Text.Json.JsonSerializer.SerializeToElement(new { ws = "en", text = "x" }));

        var other = Assert.Single(SetEntryAttributionComposer.Build(_cache, Intent("apertium-sme@1b2c3d4 Public-Domain", null, First)));

        Assert.Null(ProposalOperationSlotValidator.FindConflict([append, other]));
        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([append, repeat]));
        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([append, replace]));
        Assert.NotNull(ProposalOperationSlotValidator.FindConflict([replace, append]));
        Assert.Throws<SIL.Motif.Runner.Execution.ConflictRefusal>(() => ProposalOperationSlotValidator.ValidateAppend([append], [replace]));
        Assert.Throws<SIL.Motif.Runner.Execution.ConflictRefusal>(() => ProposalOperationSlotValidator.ValidateAppend([replace], [append]));
    }

    [Fact]
    public void RunningItAgainStagesNothingAndAddsNoSecondCopy()
    {
        Run(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));

        Assert.Empty(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
        Assert.Equal(Tag, Bibliography(First));
    }

    [Fact]
    public void OnlyTheEntriesWithoutTheTagAreStaged()
    {
        Run(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));

        var operations = SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First, Second));

        Assert.Equal(CanonicalId.FromGuid(Second.Guid), Assert.Single(operations).Target);
    }

    [Fact]
    public void ExistingBibliographyTextIsKeptAndTheTagFollowsIt()
    {
        Set(First, "Smith 2019, p. 4");

        Run(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));

        Assert.Equal("Smith 2019, p. 4; " + Tag, Bibliography(First));
        Assert.Empty(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
    }

    [Fact]
    public void ATagAlreadyAmongOtherTextIsRecognised()
    {
        Set(First, "Smith 2019; " + Tag + "; Jones 2020");

        Assert.Empty(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
    }

    [Fact]
    public void ANewerRevisionOfTheSameSourceIsAddedBesideTheFirst()
    {
        Run(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));

        Run(SetEntryAttributionComposer.Build(_cache, Intent("lang-sme@c0ffee1 GPL-3.0", null, First)));

        Assert.Equal(Tag + "; lang-sme@c0ffee1 GPL-3.0", Bibliography(First));
    }

    [Fact]
    public void TheSameSourceAndRevisionUnderAnotherLicenceIsRefusedNotStatedTwice()
    {
        Run(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));

        var refusal = Assert.Throws<ContractParseException>(() =>
            SetEntryAttributionComposer.Build(_cache, Intent("lang-sme@9ba7be7 MIT", null, First)));

        Assert.Contains("GPL-3.0", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("a person to decide", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(Tag, Bibliography(First));
    }

    [Fact]
    public void TheDefaultAnalysisWritingSystemIsUsedAndAnotherAnalysisOneCanBeChosen()
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            _cache.ServiceLocator.WritingSystemManager.GetOrSet("fr", out var french);
            _cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Add(french);
        });

        var byDefault = Assert.Single(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
        var chosen = Assert.Single(SetEntryAttributionComposer.Build(_cache, Intent(Tag, "fr", First)));

        Assert.Equal("en", byDefault.After!.Value.GetProperty("ws").GetString());
        Assert.Equal("fr", chosen.After!.Value.GetProperty("ws").GetString());
        Run([chosen]);
        Assert.Equal(Tag, Bibliography(First, "fr"));
        Assert.Equal(string.Empty, Bibliography(First, "en"));
    }

    [Fact]
    public void TheTagAlreadyInAnyAnalysisWritingSystemOfTheFieldIsANoOp()
    {
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            _cache.ServiceLocator.WritingSystemManager.GetOrSet("fr", out var french);
            _cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Add(french);
        });
        Set(First, "Smith 2019; " + Tag, "fr");

        Assert.Empty(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));
        Assert.Empty(SetEntryAttributionComposer.Build(_cache, Intent(Tag, "fr", First)));
    }

    [Fact]
    public void ProseThatOnlyLooksLikeANoticeIsKeptAndNeverRefused()
    {
        Set(First, "Attribution: Data courtesy of the Sami Parliament");

        Run(SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First)));

        Assert.EndsWith("; " + Tag, Bibliography(First), StringComparison.Ordinal);
        Assert.StartsWith("Attribution: Data courtesy", Bibliography(First), StringComparison.Ordinal);
    }

    [Fact]
    public void FormattedMultiRunTextKeepsItsRunsWhenTheTagIsAppended()
    {
        var english = _cache.WritingSystemFactory.GetWsFromStr("en");
        var other = _cache.WritingSystemFactory.GetWsFromStr(SeededProject.RightToLeftTag);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var builder = TsStringUtils.MakeString("Smith ", english).GetBldr();
            builder.ReplaceTsString(builder.Length, builder.Length, TsStringUtils.MakeString("2019", english));
            builder.SetIntPropValues(6, 10, (int)FwTextPropType.ktptBold, (int)FwTextPropVar.ktpvEnum, (int)FwTextToggleVal.kttvForceOn);
            builder.ReplaceTsString(builder.Length, builder.Length, TsStringUtils.MakeString(" kitab", other));
            First.Bibliography.set_String(english, builder.GetString());
        });

        var operations = SetEntryAttributionComposer.Build(_cache, Intent(Tag, null, First));
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, operations);
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal("Smith 2019 kitab; " + Tag, dry.ExpectedEffects.Single().After["en"]);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var result = First.Bibliography.get_String(english);
        Assert.Equal("Smith 2019 kitab; " + Tag, result.Text);
        Assert.Equal(4, result.RunCount);
        Assert.Equal(1, result.get_Properties(1).GetIntPropValues((int)FwTextPropType.ktptBold, out _));
        Assert.Equal(other, result.get_Properties(2).GetIntPropValues((int)FwTextPropType.ktptWs, out _));
        Assert.Equal(english, result.get_Properties(3).GetIntPropValues((int)FwTextPropType.ktptWs, out _));
    }

    [Fact]
    public void AVernacularOnlyWritingSystemIsRefusedAndNamesTheAnalysisOnes()
    {
        var refusal = Assert.Throws<ContractParseException>(() =>
            SetEntryAttributionComposer.Build(_cache, Intent(Tag, SeededProject.RightToLeftTag, First)));

        Assert.Contains("not an analysis writing system", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("en", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryUnknownEntryIsRefusedTogetherWithItsLabel()
    {
        var intent = new SetEntryAttributionIntent(AttributionTag.Parse(Tag, "test"),
        [
            new(CanonicalId.FromGuid(First.Guid), "line 1"),
            new(CanonicalId.Mint(), "line 2"),
            new(CanonicalId.FromGuid(pristine.Seed.FirstSenseId), "line 3"),
        ]);

        var refusal = Assert.Throws<ContractParseException>(() => SetEntryAttributionComposer.Build(_cache, intent));

        Assert.Contains("2 problem(s)", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("entry 2 (line 2)", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("entry 3 (line 3)", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("line 1", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(string.Empty, Bibliography(First));
    }

    [Fact]
    public void TheTagMustBeSourceAtRevisionThenLicence()
    {
        foreach (var bad in new[] { "lang-sme GPL-3.0", "lang-sme@9ba7be7", "a b@c GPL", " lang-sme@9ba7be7 GPL-3.0", "x@y GPL;MIT", "x@y@z GPL" })
            Assert.Throws<ContractParseException>(() => AttributionTag.Parse(bad, "test"));
        Assert.Equal("CC BY-SA 4.0", AttributionTag.Parse("tam-gloss@1a2b CC BY-SA 4.0", "test").Licence);
    }

    [Fact]
    public void ReplaceTagReplacesInPlacePreservesOtherTagsAndRefusesEntriesWithoutOldTag()
    {
        const string oldTag = "old-src@1111111 MIT";
        const string keepTag = "keep-src@2222222 CC-BY-4.0";
        Set(First, $"{keepTag}; {oldTag}; trailing note");
        Set(Second, keepTag);

        var missing = new SetEntryAttributionIntent(AttributionTag.Parse(Tag, "test"),
            [new(CanonicalId.FromGuid(First.Guid), "line 1"), new(CanonicalId.FromGuid(Second.Guid), "line 2")],
            ReplaceTag: AttributionTag.Parse(oldTag, "test"));
        var refusal = Assert.Throws<ContractParseException>(() => SetEntryAttributionComposer.Build(_cache, missing));
        Assert.Contains("entry 2 (line 2)", refusal.Message, StringComparison.Ordinal);
        Assert.Contains(oldTag, refusal.Message, StringComparison.Ordinal);

        var replace = new SetEntryAttributionIntent(AttributionTag.Parse(Tag, "test"),
            [new(CanonicalId.FromGuid(First.Guid))], ReplaceTag: AttributionTag.Parse(oldTag, "test"));
        var operations = SetEntryAttributionComposer.Build(_cache, replace);
        Assert.Equal(AttributionOperationKinds.ReplaceInBibliography, Assert.Single(operations).Kind);
        Run(operations);

        Assert.Equal($"{keepTag}; {Tag}; trailing note", Bibliography(First));
    }

    [Fact]
    public void ReplaceTagWithEmptyNewTagRemovesOnlyTheNamedTagCleanly()
    {
        const string wrong = "isl-patronymic@abc123 CC-BY-4.0";
        const string right = "NTREX-128@2022 CC-BY-SA-4.0";
        Set(First, $"{wrong}; {right}");
        Set(Second, wrong);

        var remove = new SetEntryAttributionIntent(null,
            [new(CanonicalId.FromGuid(First.Guid)), new(CanonicalId.FromGuid(Second.Guid))],
            ReplaceTag: AttributionTag.Parse(wrong, "test"));
        Run(SetEntryAttributionComposer.Build(_cache, remove));

        Assert.Equal(right, Bibliography(First));
        Assert.Equal(string.Empty, Bibliography(Second));

        Set(First, $"{right}; {wrong}");
        Run(SetEntryAttributionComposer.Build(_cache, new(null, [new(CanonicalId.FromGuid(First.Guid))],
            ReplaceTag: AttributionTag.Parse(wrong, "test"))));
        Assert.Equal(right, Bibliography(First));
    }

    [Fact]
    public void DirectReplaceBibliographyWithIdenticalOldAndNewTextIsANoOp()
    {
        Set(First, Tag);
        var op = new OperationEnvelope(CanonicalId.Mint(), AttributionOperationKinds.ReplaceInBibliography,
            target: CanonicalId.FromGuid(First.Guid),
            after: JsonSerializer.SerializeToElement(new { ws = "en", oldText = Tag, newText = Tag }));
        Run([op]);

        Assert.Equal(Tag, Bibliography(First));
    }
}
