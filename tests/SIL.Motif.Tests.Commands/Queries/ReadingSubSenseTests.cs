using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ReadingSubSenseTests(PristineProjectFixture pristine)
{
    private sealed record Built(string Path, string Form, string NounMsa, string VerbMsa,
        (string Id, string Outline, string Gloss)[] Verb);

    // Senses: 1 (noun) > 1.1 (verb) > 1.1.1 (verb), then 2 (verb).
    private Built Build()
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        ILexEntry entry = null!;
        IMoStemMsa noun = null!, verb = null!;
        var verbSenses = new List<ILexSense>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            entry = services.GetInstance<ILexEntryFactory>().Create();
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "tolu");
            noun = services.GetInstance<IMoStemMsaFactory>().Create();
            verb = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(noun);
            entry.MorphoSyntaxAnalysesOC.Add(verb);
            ILexSense Sense(Action<ILexSense> add, IMoStemMsa msa, string gloss)
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(gloss, cache.DefaultAnalWs));
                if (msa == verb) verbSenses.Add(sense);
                return sense;
            }
            var first = Sense(entry.SensesOS.Add, noun, "sight");
            var sub = Sense(first.SensesOS.Add, verb, "see");
            Sense(sub.SensesOS.Add, verb, "notice");
            Sense(entry.SensesOS.Add, verb, "meet");
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return new Built(cache.ProjectId.Path, form(entry), Guid(noun), Guid(verb),
            [.. verbSenses.Select(sense => (Guid(sense), sense.LexSenseOutline.Text, sense.Gloss.AnalysisDefaultWritingSystem.Text))]);

        static string Guid(ICmObject item) => item.Guid.ToString("D");
        static string form(ILexEntry entry) => entry.LexemeFormOA.Guid.ToString("D");
    }

    [Fact]
    public void AReadingListsEverySenseOfItsAnalysisAtAnyDepthInEntryOrderWithItsNumber()
    {
        var built = Build();
        var catalog = MorphCatalog.FromFwdata(built.Path, withForms: false);

        var verb = catalog.Lexicon(built.VerbMsa);

        Assert.Equal(["1.1", "1.1.1", "2"], built.Verb.Select(sense => sense.Outline));
        Assert.Equal(built.Verb, verb.Senses!.Select(sense => (sense.Id, sense.Outline!, sense.GlossIn("en")!)));
        Assert.Equal("see(+2)", verb.GlossLabel);
        Assert.Equal(["1"], catalog.Lexicon(built.NounMsa).Senses!.Select(sense => sense.Outline));
        var morph = new ReadingMorph(built.Form, built.VerbMsa, "tolu", MorphPlace.NotRecorded, Lexicon: verb);
        var json = ParseJson.Of(RowParse.Of("tolu", new WordReadings(ReadingStates.Parsed, [new WordReading([morph])])), ["en"]);
        var senses = json["readings"]![0]!["morphs"]![0]!["lexicon"]!["senses"]!.AsArray();
        Assert.Equal(["1.1", "1.1.1", "2"], senses.Select(sense => (string)sense!["outline"]!));
    }

    [Fact]
    public void ASubSenseIsNamedAsASenseTargetOfItsAnalysis()
    {
        var built = Build();
        var forms = MorphCatalog.FromFwdata(built.Path, withForms: true).Forms!;

        Assert.Equal(built.VerbMsa, forms.SenseTarget(built.Verb[1].Id)!.Value.Msa);
    }

    [Fact]
    public void TheListedSensesStayOutOfTheIdentityOfAReading()
    {
        var built = Build();
        using var read = BaselineReadCache.Open(built.Path);
        var parsed = new ParseAnalysis([new ParseMorph(built.Form, built.VerbMsa, null, null)]);

        var signature = new ReadingSignatureReader(read.Cache).Read(parsed);

        // Saved readings already counted the sub-senses as candidates, so listing them changes no identity.
        Assert.Equal(built.Verb.Select(sense => CanonicalId.FromGuid(System.Guid.Parse(sense.Id)).Value).Order(StringComparer.Ordinal),
            signature.Morphemes[0].SenseCandidates);
    }
}
