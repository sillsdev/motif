using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Converters;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.WritingSystems;

/// <summary>Transduction fills a second writing system from the first once, counts what it did, and never overwrites by default.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class TransduceFormsTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly List<LcmCache> _caches = [];

    public void Dispose()
    {
        foreach (var cache in _caches.Where(cache => !cache.IsDisposed)) cache.Dispose();
    }

    [Fact]
    public void EveryFormWithSourceTextIsFilledOnceAndAnApplyStoresIt()
    {
        var (cache, from) = ProjectWithTarget();
        var expected = cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances()
            .Count(form => !string.IsNullOrEmpty(form.Form.get_String(cache.WritingSystemFactory.GetWsFromStr(from)).Text));
        Assert.True(expected > 0, "the sample project has lexeme forms to convert");

        var intent = new TransduceFormsIntent(from, "ta-Latn", "test-upper", false);
        var plan = TransduceFormsComposer.Plan(cache, intent, text => text.ToUpperInvariant());

        var forms = plan.Counts["lexemeForms"].Filled + plan.Counts["allomorphs"].Filled;
        Assert.Equal(expected, forms);
        Assert.Equal(plan.Operations.Count, plan.Counts.Values.Sum(counts => counts.Filled));
        Assert.NotEmpty(plan.Examples);

        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        var run = ScratchDryRun.Of(cache, proposal);
        ProposalApplier.Apply(cache, proposal, run.Anchor, "motif-tests");

        var again = TransduceFormsComposer.Plan(cache, intent, text => text.ToUpperInvariant());
        Assert.Empty(again.Operations);
        Assert.Equal(plan.Counts["lexemeForms"].Filled, again.Counts["lexemeForms"].Skipped);
    }

    [Fact]
    public void AFilledTargetIsOnlyReplacedWhenOverwriteIsGiven()
    {
        var (cache, from) = ProjectWithTarget();
        var first = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text + "1");
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, first.Operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests");

        var kept = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text + "2");
        var replaced = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", true), text => text + "2");

        Assert.Empty(kept.Operations);
        Assert.Equal(first.Operations.Count, replaced.Operations.Count);
    }

    [Fact]
    public void AConverterThatReturnsNothingCountsEachFormAsFailed()
    {
        var (cache, from) = ProjectWithTarget();
        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), _ => string.Empty);
        Assert.Empty(plan.Operations);
        Assert.True(plan.Counts.Values.Sum(counts => counts.Failed) > 0);
    }

    [Fact]
    public void ATargetThatIsNotAVernacularWritingSystemIsRefusedWithTheRemedy()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var from = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var failure = Assert.Throws<InvalidOperationException>(() =>
            TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text));
        Assert.Contains("compose-add-vernacular-writing-system", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownConverterIdIsRefused() =>
        Assert.Throws<UnknownConverterException>(() => ScriptConverter.Open("No-Such-Script"));

    private (LcmCache Cache, string From) ProjectWithTarget()
    {
        var cache = pristine.NewScratch();
        _caches.Add(cache);
        var from = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var add = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
            AddVernacularWritingSystemComposer.Build(cache, new("ta-Latn", null)));
        ProposalApplier.Apply(cache, add, ScratchDryRun.Of(cache, add).Anchor, "motif-tests");
        return (cache, from);
    }
}
