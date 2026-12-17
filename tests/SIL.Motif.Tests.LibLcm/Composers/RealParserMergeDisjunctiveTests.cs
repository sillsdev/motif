using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// The Tamil shape on the real parser: a stem takes two suffix entries whose environments both hold. Merged into one entry the
/// forms are disjunctive, the later reading is lost, and the Dry Run, given the parse the Baseline would have, warned first.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RealParserMergeDisjunctiveTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public async Task TwoSuffixEntriesATakesBothMergedLoseOneReadingAndTheDryRunWarnedBeforehand()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "k", "a", "t", "v", "p");
        var ws = Anal(cache);
        var verb = Created(ApplyOps(cache, AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var slot = ApplyOps(cache, AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "SLOT", ws, false)))
            .Operations.Single(op => op.Kind == PartOfSpeechAffixSlotsOperationKinds.Create).EntityId!.Value;
        ApplyOps(cache, AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "Template", ws, [], [slot], true)));
        var stem = AddStem(cache, "kat", verb);
        var (formVa, entryVa) = Suffix(cache, "va", slot, verb, "/ t _");
        var (formPpa, entryPpa) = Suffix(cache, "ppa", slot, verb, "/ a t _");
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);
        var before = new List<BaselineParsedWord>();
        foreach (var word in new[] { "katva", "katppa" })
        {
            var readings = await Readings(tracer, path, word);
            Assert.Single(readings);
            before.Add(new BaselineParsedWord(word, [.. readings.Select(forms => new BaselineParsedReading(forms))]));
        }

        var proposal = Proposal(MergeLexicalEntriesComposer.Build(cache, new MergeLexicalEntriesIntent(entryPpa, entryVa)));
        var warning = Assert.Single(ScratchDryRun.Of(cache, proposal, BaselineParseUse.Of(before)).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning"), effect => effect.After["warning"].Contains("'kat'", StringComparison.Ordinal));
        Assert.Contains("1 stem(s)", warning.After["warning"], StringComparison.Ordinal);

        ApplyOps(cache, MergeLexicalEntriesComposer.Build(cache, new MergeLexicalEntriesIntent(entryPpa, entryVa)));
        new FwDataProjectLoader().SavePrivate(cache);
        var after = (await Readings(tracer, path, "katva")).Count + (await Readings(tracer, path, "katppa")).Count;
        Assert.True(after < 2, $"expected a lost reading, got {after}");
        Assert.NotEqual(formVa, formPpa);
        Assert.NotEqual(stem.Form, formVa);
    }

    private static async Task<List<CanonicalId[]>> Readings(PanGlossTracer tracer, string path, string word)
    {
        var outcome = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(path, word, CancellationToken.None));
        Assert.True(outcome.Details!.SearchCompleted, word);
        return outcome.Document!.Analyses.Select(analysis => analysis.Morphs
            .Select(morph => CanonicalId.FromGuid(Guid.Parse(morph.FormId!))).ToArray()).ToList();
    }

    private static (CanonicalId Form, CanonicalId Entry) Suffix(LcmCache cache, string form, CanonicalId slot,
        CanonicalId category, string environment)
    {
        var created = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category, Slots: [slot]))));
        var id = Created(created, LexEntryLexemeFormOperationKinds.CreateLexemeForm);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
            env.StringRepresentation = TsStringUtils.MakeString(environment, cache.DefaultVernWs);
            ((IMoAffixAllomorph)Get<IMoForm>(cache, id)).PhoneEnvRC.Add(env);
        });
        return (id, Created(created, LexDbEntriesOperationKinds.Create));
    }
}
