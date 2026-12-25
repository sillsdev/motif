using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Queries;

/// <summary>
/// Advisory check for <c>LanguageProject.HomographWs</c> in <c>grammar check</c>.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class HomographWsAdvisoryTests(PristineProjectFixture pristine)
{
    [Fact]
    public void MatchingDefaultVernacularHomographWsProducesNoAdvisory()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = Vern(cache));

        Assert.Null(GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache));
    }

    [Fact]
    public void SecondaryCurrentVernacularHomographWsProducesNoAdvisory()
    {
        using var cache = pristine.NewScratch();
        ApplyOps(cache, AddVernacularWritingSystemComposer.Build(cache, new("qaa", "Synthetic")));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = "qaa");

        Assert.Null(GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache));
    }

    [Fact]
    public void MismatchedHomographWsEmitsAdvisoryNamingCurrentDefaultAndRepairCommand()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        var analWs = Anal(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = analWs);

        var advisory = GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache);

        Assert.NotNull(advisory);
        Assert.Equal(GrammarCheckAdvisoryCodes.HomographWritingSystemMismatch, advisory.Code);
        Assert.Contains(analWs, advisory.Message, StringComparison.Ordinal);
        Assert.Contains(vernWs, advisory.Message, StringComparison.Ordinal);
        Assert.Contains("compose-set-homograph-ws", advisory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyHomographWsEmitsAdvisoryNamingUnsetDefaultAndRepairCommand()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = string.Empty);

        var advisory = GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache);

        Assert.NotNull(advisory);
        Assert.Equal(GrammarCheckAdvisoryCodes.HomographWritingSystemMismatch, advisory.Code);
        Assert.Contains("unset", advisory.Message, StringComparison.Ordinal);
        Assert.Contains(vernWs, advisory.Message, StringComparison.Ordinal);
        Assert.Contains("compose-set-homograph-ws", advisory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WhitespaceOrPaddedHomographWsEmitsAdvisory()
    {
        using var cache = pristine.NewScratch();
        var vernWs = Vern(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = "   ");

        var whitespace = GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache);
        Assert.NotNull(whitespace);
        Assert.Equal(GrammarCheckAdvisoryCodes.HomographWritingSystemMismatch, whitespace.Code);
        Assert.Contains("whitespace", whitespace.Message, StringComparison.Ordinal);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.HomographWs = $" {vernWs} ");

        var padded = GrammarAdvisorySweep.HomographWritingSystemAdvisory(cache);
        Assert.NotNull(padded);
        Assert.Equal(GrammarCheckAdvisoryCodes.HomographWritingSystemMismatch, padded.Code);
        Assert.Contains($"' {vernWs} '", padded.Message, StringComparison.Ordinal);
    }
}
