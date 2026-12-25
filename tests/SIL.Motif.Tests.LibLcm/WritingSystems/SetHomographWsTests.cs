using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>
/// End-to-end tests for <c>compose-set-homograph-ws</c>: validates current vernacular writing systems,
/// previews changed homograph numbers in Dry Run, clears spurious numbers while keeping genuine homographs,
/// and removes the <c>grammar check</c> advisory.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SetHomographWsTests(PristineProjectFixture pristine)
{
    [Fact]
    public void NonVernacularOrUnknownWritingSystemIsRefused()
    {
        using var cache = pristine.NewScratch();
        var analWs = Anal(cache);

        var wrongRole = Assert.Throws<InvalidOperationException>(() =>
            SetHomographWsComposer.Build(cache, new(analWs)));
        Assert.Contains("current vernacular writing systems", wrongRole.Message, StringComparison.Ordinal);

        var unknown = Assert.Throws<InvalidOperationException>(() =>
            SetHomographWsComposer.Build(cache, new("zz-unknown")));
        Assert.Contains("current vernacular writing systems", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RepairClearsSpuriousNumbersKeepsGenuineHomographsAndRemovesAdvisory()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var analWs = Anal(cache);
        var verb = AddCategory(cache, "Verb");
        var alpha = AddStem(cache, "alpha", verb).Entry;
        var beta = AddStem(cache, "beta", verb).Entry;
        var twin1 = AddStem(cache, "gamma", verb).Entry;
        var twin2 = AddStem(cache, "delta", verb).Entry;

        // Corrupt HomographWs to the analysis WS and set vernacular citation forms to trigger spurious numbering.
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.HomographWs = analWs;
            Get<ILexEntry>(cache, alpha).CitationForm.set_String(cache.DefaultVernWs, "alpha");
            Get<ILexEntry>(cache, beta).CitationForm.set_String(cache.DefaultVernWs, "beta");
            Get<ILexEntry>(cache, twin1).CitationForm.set_String(cache.DefaultVernWs, "shared");
            Get<ILexEntry>(cache, twin2).CitationForm.set_String(cache.DefaultVernWs, "shared");
        });
        Assert.Equal([1, 2, 3, 4], new[] { alpha, beta, twin1, twin2 }
            .Select(id => Get<ILexEntry>(cache, id).HomographNumber).Order().ToArray());
        Assert.NotNull(GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache));

        var proposal = Proposal(SetHomographWsComposer.Build(cache, new(vernWs)));
        var dryRun = ScratchDryRun.Of(cache, proposal);
        var preview = Assert.Single(dryRun.ExpectedEffects, effect => effect.Preview is not null).Preview!.Value;
        Assert.Equal(analWs, preview.GetProperty("homographWs").GetProperty("before").GetString());
        Assert.Equal(vernWs, preview.GetProperty("homographWs").GetProperty("after").GetString());
        Assert.Equal(4, preview.GetProperty("changedCount").GetInt32());

        // Live cache unchanged after Dry Run.
        Assert.Equal(analWs, cache.LangProject.HomographWs);

        var receipt = ProposalApplier.Apply(cache, proposal, dryRun.Anchor, "motif-tests", "", ApplyModes.Person);
        Assert.False(receipt.AlreadyApplied);
        Assert.Equal(vernWs, cache.LangProject.HomographWs);
        Assert.Equal([0, 0], new[] { alpha, beta }.Select(id => Get<ILexEntry>(cache, id).HomographNumber).ToArray());
        Assert.Equal([1, 2], new[] { twin1, twin2 }.Select(id => Get<ILexEntry>(cache, id).HomographNumber).Order().ToArray());
        Assert.Null(GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache));

        // Adding another unrelated entry with a citation form after repair keeps HomographNumber == 0.
        var epsilon = AddStem(cache, "epsilon", verb).Entry;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            Get<ILexEntry>(cache, epsilon).CitationForm.set_String(cache.DefaultVernWs, "epsilon"));
        Assert.Equal(0, Get<ILexEntry>(cache, epsilon).HomographNumber);
    }
}
