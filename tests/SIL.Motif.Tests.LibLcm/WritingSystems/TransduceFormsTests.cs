using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Worker.Store;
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
        var failure = Assert.Throws<TransduceWritingSystemException>(() =>
            TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "x", false), text => text));
        Assert.Contains("compose-add-vernacular-writing-system", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownConverterIdIsRefused() =>
        Assert.Throws<UnknownConverterException>(() => ScriptConverter.Open("No-Such-Script"));

    [Fact]
    public void WordformsPhonemeCodesAndAllomorphsAreAllFilledAndStored()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("tamil", null), ("kadal", null)], "ka", allomorph: "kal");
        var to = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());

        Assert.True(plan.Counts["wordforms"].Filled >= 2);
        Assert.Equal(1, plan.Counts["phonemeCodes"].Filled);
        Assert.True(plan.Counts["allomorphs"].Filled >= 1, "an alternate form is an allomorph, not a lexeme form");
        Assert.True(plan.Examples.Count(example => example.Kind == "wordforms") <= TransduceFormsComposer.ExamplesPerKind);
        Assert.All(plan.Operations, operation => Assert.Null(operation.Rationale));
        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        ProposalApplier.Apply(cache, proposal, ScratchDryRun.Of(cache, proposal).Anchor, "motif-tests");

        Assert.Equal("TAMIL", seeded.Wordforms[0].Form.get_String(to).Text);
        Assert.Equal("KADAL", seeded.Wordforms[1].Form.get_String(to).Text);
        Assert.Equal("KA", seeded.Code.Representation.get_String(to).Text);
        Assert.Equal("KAL", seeded.Allomorph!.Form.get_String(to).Text);
    }

    [Fact]
    public void AWordformWhoseResultAnotherWordformHoldsIsFailedAndNotStaged()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("ab", null), ("zz", "AB")], null);

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());

        var example = Assert.Single(plan.Examples, item => item.Outcome == "duplicate");
        Assert.Equal(("wordforms", "ab", "AB"), (example.Kind, example.Source, example.Result));
        Assert.Equal(1, plan.Counts["wordforms"].Failed);
        Assert.DoesNotContain(plan.Operations, operation => operation.Target == CanonicalId.FromGuid(seeded.Wordforms[0].Guid));
    }

    [Fact]
    public void TwoWordformsThatConvertToTheSameTextStageOnlyTheFirst()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("ab", null), ("AB", null)], null);

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());

        var staged = plan.Operations.Count(operation => seeded.Wordforms.Any(word => operation.Target == CanonicalId.FromGuid(word.Guid)));
        Assert.Equal(1, staged);
        Assert.Equal(1, plan.Counts["wordforms"].Failed);
        Assert.Contains(plan.Examples, item => item.Outcome == "duplicate");
    }

    [Fact]
    public void ApplyRefusesAWordformWhoseTextAnotherWordformTookAfterThePlan()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("ab", null)], null);
        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "upper", false), text => text.ToUpperInvariant());
        Seed(cache, from, [("other", "AB")], null);

        var proposal = new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, plan.Operations);
        var failure = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, proposal));

        Assert.Contains("already exists", failure.ToString(), StringComparison.Ordinal);
        Assert.Equal("", seeded.Wordforms[0].Form.get_String(cache.WritingSystemFactory.GetWsFromStr("ta-Latn")).Text ?? "");
    }

    [Fact]
    public void AFormAlreadyEqualToTheResultInNfdIsSkippedEvenWithOverwrite()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("a", "\u0101")], null);

        var plan = TransduceFormsComposer.Plan(cache, new(from, "ta-Latn", "fixed", true), _ => "\u0101");

        Assert.DoesNotContain(plan.Operations, operation => operation.Target == CanonicalId.FromGuid(seeded.Wordforms[0].Guid));
        Assert.True(plan.Counts["wordforms"].Skipped >= 1);
    }

    [Fact]
    public void ForTheCommandWriteStagesOneDraftThatAnApplyFills()
    {
        var (cache, from) = ProjectWithTarget();
        var seeded = Seed(cache, from, [("tamil", null), .. Enumerable.Range(0, 200).Select(index => ($"word{index}", (string?)null))], null);
        new FwDataProjectLoader().Save(cache);
        var path = cache.ProjectId.Path;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.New(new(path, version, "transduce", "Fill ta-Latn")).Succeeded);

        var dry = FormsTransduceCommand.Run(new(path, from, "ta-latn", "Any-Upper"));
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        Assert.False(dry.Value!.Written);
        Assert.Equal("ta-Latn", dry.Value.To);

        var written = FormsTransduceCommand.Run(new(path, from, "ta-Latn", "Any-Upper", Write: true, Draft: "transduce"));
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(dry.Value.Filled, written.Value!.Filled);
        Assert.True(written.Value.Examples.Count <= 4 * 2 * TransduceFormsComposer.ExamplesPerKind);
        var finalized = ProposalCommands.Finalize(new FinalizeRequest(path, version, "transduce"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

        Proposal stored;
        string json;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var (record, envelope) = new ProposalRepository(database).GetFinalized(CanonicalId.Parse(finalized.Value!.ProposalId));
            stored = envelope;
            json = record.ProposalJson!;
        }
        // 90,000 wordforms must not put tens of megabytes in the Draft: one write is its id, kind, target and text only.
        var bytesPerOperation = Encoding.UTF8.GetByteCount(json) / stored.Operations.Count;
        Assert.True(bytesPerOperation < 300, $"{bytesPerOperation} bytes per operation");
        Assert.Equal(written.Value.Filled, stored.Operations.Count);
        Assert.All(stored.Operations, operation => Assert.Null(operation.Rationale));
        ProposalApplier.Apply(cache, stored, ScratchDryRun.Of(cache, stored).Anchor, "motif-tests");
        Assert.Equal("TAMIL", seeded.Wordforms[0].Form.get_String(cache.WritingSystemFactory.GetWsFromStr("ta-Latn")).Text);
    }

    private sealed record Seeded(IWfiWordform[] Wordforms, IPhCode Code, IMoStemAllomorph? Allomorph);

    /// <summary>Adds wordforms (source, optional existing target), one phoneme with one code, and optionally an alternate form.</summary>
    private static Seeded Seed(LcmCache cache, string from, (string Source, string? Target)[] words, string? code, string? allomorph = null)
    {
        var fromWs = cache.WritingSystemFactory.GetWsFromStr(from);
        var toWs = cache.WritingSystemFactory.GetWsFromStr("ta-Latn");
        var services = cache.ServiceLocator;
        var created = new List<IWfiWordform>();
        IPhCode? phCode = null;
        IMoStemAllomorph? alternate = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var (source, target) in words)
            {
                var word = services.GetInstance<IWfiWordformFactory>().Create();
                word.Form.set_String(fromWs, TsStringUtils.MakeString(source, fromWs));
                if (target is not null) word.Form.set_String(toWs, TsStringUtils.MakeString(target.Normalize(NormalizationForm.FormD), toWs));
                created.Add(word);
            }
            if (code is not null)
            {
                var sets = cache.LangProject.PhonologicalDataOA.PhonemeSetsOS;
                if (sets.Count == 0) sets.Add(services.GetInstance<IPhPhonemeSetFactory>().Create());
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                sets[0].PhonemesOC.Add(phoneme);
                phCode = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(phCode);
                phCode.Representation.set_String(fromWs, TsStringUtils.MakeString(code, fromWs));
            }
            if (allomorph is not null)
            {
                var entry = services.GetInstance<ILexEntryRepository>().AllInstances().First();
                alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(alternate);
                alternate.Form.set_String(fromWs, TsStringUtils.MakeString(allomorph, fromWs));
            }
        });
        return new Seeded([.. created], phCode!, alternate);
    }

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
