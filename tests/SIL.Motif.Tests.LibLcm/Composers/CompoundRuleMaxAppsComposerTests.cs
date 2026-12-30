using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class CompoundRuleMaxAppsComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void AuthoringWithMaxAppsCreatesTheRuleAndItsEntryAndEditingItBackToOneRemovesIt()
    {
        SetParameters("<ParserParameters><XAmple><MaxRoots>2</MaxRoots></XAmple><HC><Strata /></HC></ParserParameters>");

        var rule = Author(CompoundRulePayload.Endocentric, maxApps: 3);

        Assert.Equal("<ParserParameters><XAmple><MaxRoots>2</MaxRoots></XAmple><HC><Strata /></HC>" +
            $"<CompoundRules><CompoundRule guid=\"{rule.Guid}\" maxApps=\"3\" /></CompoundRules></ParserParameters>", Parameters);

        Edit(rule, expected: 3, maxApps: 1);

        Assert.Equal("<ParserParameters><XAmple><MaxRoots>2</MaxRoots></XAmple><HC><Strata /></HC></ParserParameters>", Parameters);
    }

    [Fact]
    public void EditingKeepsTheOtherOptionsAndTheOtherRules()
    {
        var rule = Author(CompoundRulePayload.Endocentric);
        SetParameters($"<ParserParameters><CompoundRules><CompoundRule guid=\"other\" maxApps=\"4\" />" +
            $"<CompoundRule guid=\"{rule.Guid}\" maxApps=\"1\" inflectBeforeCompounding=\"true\" /></CompoundRules></ParserParameters>");
        var original = Parameters;

        Edit(rule, expected: null, maxApps: 2);

        var raised = original.Replace("maxApps=\"1\"", "maxApps=\"2\"", StringComparison.Ordinal);
        Assert.Equal(raised, Parameters);

        Edit(rule, expected: 2, maxApps: 1);

        Assert.Equal(original, Parameters);
    }

    [Fact]
    public void AValueTheRuleAlreadyHasStagesNothingAndAStaleOneIsRefused()
    {
        var rule = Author(CompoundRulePayload.Endocentric);

        Assert.Empty(EditCompoundRuleComposer.Build(_cache, Intent(rule, 1, 1)));
        var refusal = Assert.ThrowsAny<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache, Intent(rule, 2, 3)));

        Assert.Equal(RefusalCodes.CompoundRuleMaxAppsStale, Code(refusal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void ACountOutsideFieldWorksRangeIsRefused(int count)
    {
        var rule = Author(CompoundRulePayload.Endocentric);

        var edit = Assert.ThrowsAny<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache, Intent(rule, null, count)));
        var author = Assert.ThrowsAny<InvalidOperationException>(() => Author(CompoundRulePayload.Endocentric, count));

        Assert.Equal(RefusalCodes.CompoundRuleInvalidMaxApps, Code(edit));
        Assert.Equal(RefusalCodes.CompoundRuleInvalidMaxApps, Code(author));
    }

    [Fact]
    public void AnExocentricRuleIsRefusedWithTheReason()
    {
        var rule = Author(CompoundRulePayload.Exocentric);

        var edit = Assert.ThrowsAny<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache, Intent(rule, null, 2)));
        var author = Assert.ThrowsAny<InvalidOperationException>(() => Author(CompoundRulePayload.Exocentric, 2));

        foreach (var refusal in new[] { edit, author })
        {
            Assert.Equal(RefusalCodes.CompoundRuleMaxAppsExocentric, Code(refusal));
            Assert.Contains("endocentric rules only", refusal.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BrokenParserSettingsRefuseBothComposersInPlainWords()
    {
        var rule = Author(CompoundRulePayload.Endocentric);
        SetParameters("<ParserParameters><CompoundRules>");

        var edit = Assert.Throws<InvalidOperationException>(() => EditCompoundRuleComposer.Build(_cache, Intent(rule, null, 2)));
        var author = Assert.Throws<InvalidOperationException>(() => Author(CompoundRulePayload.Endocentric, 2));

        foreach (var refusal in new[] { edit, author })
            Assert.Contains("not well-formed XML, so nothing was staged", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MaxRootsAndANewRuleWithMaxAppsApplyRepeatAndUndoAsOneProposal()
    {
        const string original = "<ParserParameters><HC><Strata /></HC></ParserParameters>";
        SetParameters(original);
        var rules = _cache.LangProject.MorphologicalDataOA.CompoundRulesOS;
        var before = rules.Count;
        var noun = CanonicalId.FromGuid(_cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Guid);
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
        [
            .. SetMaxRootsComposer.Build(_cache, new(3)),
            .. AuthorCompoundRuleComposer.Build(_cache,
                new(CompoundRulePayload.Endocentric, null, noun, noun, true, null, MaxApps: 2)),
        ]);

        var dryRun = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(original, Parameters);
        Assert.Equal(before, rules.Count);

        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        var applied = Parameters;
        Assert.Equal(before + 1, rules.Count);
        Assert.Equal(3, MaxRootsParserParameters.Read(applied));
        Assert.Equal(2, CompoundRuleMaxAppsParserParameters.Read(applied, rules.Last().Guid));

        var repeat = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "",
            SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.True(repeat.AlreadyApplied);
        Assert.Equal(applied, Parameters);
        Assert.Equal(before + 1, rules.Count);

        _cache.ActionHandlerAccessor.Undo();

        Assert.Equal(original, Parameters);
        Assert.Equal(before, rules.Count);
    }

    private static string Code(Exception refusal) =>
        Assert.IsAssignableFrom<SIL.Motif.Runner.Execution.ProposalRefusalException>(refusal).Code;

    private string Parameters => _cache.LangProject.MorphologicalDataOA.ParserParameters;

    private void SetParameters(string xml) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            _cache.LangProject.MorphologicalDataOA.ParserParameters = xml);

    private IMoCompoundRule Author(string kind, int? maxApps = null)
    {
        var noun = CanonicalId.FromGuid(_cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Guid);
        var exocentric = kind == CompoundRulePayload.Exocentric;
        SoundSystemComposerTests.Execute(_cache, AuthorCompoundRuleComposer.Build(_cache,
            new(kind, null, noun, noun, true, exocentric ? noun : null, MaxApps: maxApps)));
        return _cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Last();
    }

    private static EditCompoundRuleIntent Intent(IMoCompoundRule rule, int? expected, int maxApps) =>
        new(CanonicalId.FromGuid(rule.Guid), null, null, ExpectedMaxApps: expected, MaxApps: maxApps);

    private void Edit(IMoCompoundRule rule, int? expected, int maxApps) =>
        SoundSystemComposerTests.Execute(_cache, EditCompoundRuleComposer.Build(_cache, Intent(rule, expected, maxApps)));
}
