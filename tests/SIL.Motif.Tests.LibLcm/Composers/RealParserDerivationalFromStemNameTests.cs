using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>Checks with PanGloss that a derivational affix's From Stem Name reaches the parser. A positive reading on the named allomorph is not asserted: PanGloss 0.39.18 gave none, open for the conformance lead.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class RealParserDerivationalFromStemNameTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    private static readonly string[] Letters = ["p", "a", "g", "k", "u", "n", "l", "i", "t"];

    [RealParserFact]
    public async Task ADerivationalPrefixWithAFromStemNameStopsAttachingToAStemWithoutItAndClearingRestoresTheReading()
    {
        using var cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(cache, Letters);
        var verb = Created(ApplyOps(cache, AuthorPartOfSpeechComposer.Build(cache,
            new AuthorPartOfSpeechIntent("Verb", Anal(cache), "V"))), CmPossibilityListPossibilitiesOperationKinds.Create);
        var noun = AddCategory(cache, "Noun");
        var (feature, imperative) = AddFeature(cache);
        var imprt = Created(ApplyOps(cache, AuthorStemNameComposer.Build(cache, new(verb, "V Imprt stem", Anal(cache),
            [[new(feature, imperative)]]))), PartOfSpeechStemNamesOperationKinds.Create);
        var names = new Dictionary<CanonicalId, string>(CanonicalId.ByGuid);
        var named = AddStem(cache, "kaun", verb);
        var plain = AddStem(cache, "lilit", verb);
        names[named.Form] = "kaun";
        names[plain.Form] = "lilit";
        ApplyOps(cache, EditStemAllomorphStemNameComposer.Build(cache, new(named.Form, null, imprt)));
        var created = ApplyOps(cache, AuthorAffixProcessComposer.Build(cache, new AuthorAffixProcessIntent(
            MorphType(MoMorphTypeTags.kguidMorphPrefix), "agentive", Anal(cache),
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, verb, noun),
            [new("rest", Remaining: true)],
            [new(Insert: [Phoneme(cache, "p"), Phoneme(cache, "a"), Phoneme(cache, "g")]), new(Copy: "rest")])));
        var msa = Created(created, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        names[Created(created, LexEntryLexemeFormOperationKinds.CreateLexemeForm)] = "pag";
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        using var invoker = new PanGlossInvoker();
        var tracer = new PanGlossTracer(invoker);

        var withoutName = (await Readings(tracer, path, "pagkaun", names), await Readings(tracer, path, "paglilit", names));

        ApplyOps(cache, EditDerivationalAffixRestrictionComposer.Build(cache, new(msa, FromStemName: imprt)));
        Assert.Equal(imprt.ToGuid(), Get<IMoDerivAffMsa>(cache, msa).FromStemNameRA!.Guid);
        new FwDataProjectLoader().SavePrivate(cache);
        var withName = (await Readings(tracer, path, "pagkaun", names), await Readings(tracer, path, "paglilit", names));

        ApplyOps(cache, EditDerivationalAffixRestrictionComposer.Build(cache, new(msa, ClearFromStemName: true)));
        new FwDataProjectLoader().SavePrivate(cache);
        var cleared = (await Readings(tracer, path, "pagkaun", names), await Readings(tracer, path, "paglilit", names));

        Assert.Equal(["pag+lilit"], withoutName.Item2);
        Assert.Empty(withName.Item2);
        Assert.Equal(withoutName.Item1, cleared.Item1);
        Assert.Equal(withoutName.Item2, cleared.Item2);
    }

    private static (CanonicalId Feature, CanonicalId Value) AddFeature(LcmCache cache)
    {
        IFsClosedFeature tam = null!;
        IFsSymFeatVal imperative = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            tam = services.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(tam);
            tam.Name.set_String(cache.DefaultAnalWs, "tam");
            tam.Abbreviation.set_String(cache.DefaultAnalWs, "tam");
            imperative = services.GetInstance<IFsSymFeatValFactory>().Create();
            tam.ValuesOC.Add(imperative);
            imperative.Name.set_String(cache.DefaultAnalWs, "imp");
            imperative.Abbreviation.set_String(cache.DefaultAnalWs, "imp");
        });
        return (Id(tam), Id(imperative));
    }

    private async Task<string[]> Readings(PanGlossTracer tracer, string path, string word,
        IReadOnlyDictionary<CanonicalId, string> names)
    {
        var outcome = Assert.IsType<PanGlossTraceOutcome.Completed>(
            await tracer.TraceAsync(path, word, CancellationToken.None));
        var details = outcome.Details!;
        Assert.True(details.SearchCompleted, word);
        Assert.False(details.Capped || details.TimedOut || details.InvalidShape, word);
        var readings = outcome.Document!.Analyses.Select(analysis => string.Join("+", analysis.Morphs.Select(morph =>
            names.TryGetValue(CanonicalId.FromGuid(Guid.Parse(morph.FormId!)), out var name) ? name : "?" + morph.Form)))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        output.WriteLine($"{word}: {(readings.Length == 0 ? "no analysis" : string.Join(" | ", readings))}");
        return readings;
    }

    private static CanonicalId Phoneme(LcmCache cache, string text) =>
        CanonicalId.FromGuid(cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC
            .SelectMany(phoneme => phoneme.CodesOS.Select(code => (Code: code, Phoneme: phoneme)))
            .Single(pair => pair.Code.Representation.get_String(cache.DefaultVernWs)?.Text == text).Phoneme.Guid);
}
