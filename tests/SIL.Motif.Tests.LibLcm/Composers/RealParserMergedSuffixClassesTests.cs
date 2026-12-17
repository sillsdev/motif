using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Two suffix entries with one spelling and different inflection classes, merged, still parse as before: each stem
/// class reads the suffix, and each of three classes reads its own form.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RealParserMergedSuffixClassesTests(PristineProjectFixture pristine)
{
    [RealParserFact]
    public async Task AMergedSuffixKeepsEachFormsInflectionClassForTheParser()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, "k", "a", "t", "m", "o", "r", "s", "u");
        var ws = Anal(cache);
        var verb = Created(ApplyOps(cache, AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent("Verb", ws, "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var classA = AddInflectionClass(cache, verb, "Class A");
        var classB = AddInflectionClass(cache, verb, "Class B");
        var classC = AddInflectionClass(cache, verb, "Class C");
        var slot = ApplyOps(cache, AuthorAffixSlotComposer.Build(cache, new AuthorAffixSlotIntent(verb, "SLOT", ws, false)))
            .Operations.Single(op => op.Kind == PartOfSpeechAffixSlotsOperationKinds.Create).EntityId!.Value;
        ApplyOps(cache, AuthorAffixTemplateComposer.Build(cache,
            new AuthorAffixTemplateIntent(verb, "Template", ws, [], [slot], true)));
        var kat = AddStem(cache, "kat", verb, classA);
        var mot = AddStem(cache, "mot", verb, classB);
        var sut = AddStem(cache, "sut", verb, classC);
        var (forA, entryA) = Suffix(cache, "ra", slot, verb, [classA]);
        var (forB, entryB) = Suffix(cache, "ra", slot, verb, [classB]);
        var (forC, entryC) = Suffix(cache, "ra", slot, verb, [classC]);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);
        Assert.Equal([[kat.Form, forA]], await Readings(tracer, path, "katra"));
        Assert.Equal([[mot.Form, forB]], await Readings(tracer, path, "motra"));

        ApplyOps(cache, [
            .. MergeLexicalEntriesComposer.Build(cache, new MergeLexicalEntriesIntent(entryB, entryA)),
            .. MergeLexicalEntriesComposer.Build(cache, new MergeLexicalEntriesIntent(entryC, entryA))]);
        new FwDataProjectLoader().SavePrivate(cache);

        Assert.Equal([[kat.Form, forA]], await Readings(tracer, path, "katra"));
        Assert.Equal([[mot.Form, forB]], await Readings(tracer, path, "motra"));
        Assert.Equal([[sut.Form, forC]], await Readings(tracer, path, "sutra"));
        var survivor = Get<ILexEntry>(cache, entryA);
        Assert.DoesNotContain(survivor.AlternateFormsOS.Append(survivor.LexemeFormOA),
            form => form.Form.VernacularDefaultWritingSystem.Text.Contains('\uE000'));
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
        CanonicalId category, IReadOnlyList<CanonicalId> classes)
    {
        var created = ApplyOps(cache, AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(form,
            Vern(cache), MorphType(MoMorphTypeTags.kguidMorphSuffix), form, Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Inflectional, category, Slots: [slot]), null, classes)));
        return (Created(created, LexEntryLexemeFormOperationKinds.CreateLexemeForm),
            Created(created, LexDbEntriesOperationKinds.Create));
    }
}
