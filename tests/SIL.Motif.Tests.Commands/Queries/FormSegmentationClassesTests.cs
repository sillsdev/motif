using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Verifies <see cref="FormSegmentation.Classes"/> reads vowel/consonant/group classes from LibLCM natural classes, features and BasicIPASymbol.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class FormSegmentationClassesTests(PristineProjectFixture pristine)
{
    private static IPhPhoneme AddPhoneme(LcmCache cache, IPhPhonemeSet set, int analWs, int vernWs, string name, string code, string? ipa = null)
    {
        var services = cache.ServiceLocator;
        var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
        set.PhonemesOC.Add(phoneme);
        phoneme.Name.set_String(analWs, TsStringUtils.MakeString(name, analWs));
        var phCode = services.GetInstance<IPhCodeFactory>().Create();
        phoneme.CodesOS.Add(phCode);
        phCode.Representation.set_String(vernWs, TsStringUtils.MakeString(code, vernWs));
        if (ipa is not null) phoneme.BasicIPASymbol = TsStringUtils.MakeString(ipa, analWs);
        return phoneme;
    }

    private string SeedProject(Action<LcmCache, IPhPhonData, IPhPhonemeSet, int, int> seed)
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var data = cache.LangProject.PhonologicalDataOA ??= services.GetInstance<IPhPhonDataFactory>().Create();
            var set = services.GetInstance<IPhPhonemeSetFactory>().Create();
            data.PhonemeSetsOS.Add(set);
            seed(cache, data, set, cache.DefaultAnalWs, cache.DefaultVernWs);
        });
        loader.Save(cache);
        return file;
    }

    [Fact]
    public void ReadsNaturalClassesForNonLatinVowelsConsonantsAndGroups()
    {
        var file = SeedProject((cache, data, set, analWs, vernWs) =>
        {
            var services = cache.ServiceLocator;
            var a = AddPhoneme(cache, set, analWs, vernWs, "alpha", "α");
            var e = AddPhoneme(cache, set, analWs, vernWs, "epsilon", "ε");
            var o = AddPhoneme(cache, set, analWs, vernWs, "omicron", "ο");
            var l = AddPhoneme(cache, set, analWs, vernWs, "lambda", "λ");
            var g = AddPhoneme(cache, set, analWs, vernWs, "gamma", "γ");
            var s = AddPhoneme(cache, set, analWs, vernWs, "sigma", "σ");

            var vowels = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(vowels);
            vowels.Name.set_String(analWs, TsStringUtils.MakeString("Vowels", analWs));
            vowels.Abbreviation.set_String(analWs, TsStringUtils.MakeString("V", analWs));
            vowels.SegmentsRC.Add(a);
            vowels.SegmentsRC.Add(e);
            vowels.SegmentsRC.Add(o);

            var consonants = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(consonants);
            consonants.Name.set_String(analWs, TsStringUtils.MakeString("Consonants", analWs));
            consonants.Abbreviation.set_String(analWs, TsStringUtils.MakeString("C", analWs));
            consonants.SegmentsRC.Add(l);
            consonants.SegmentsRC.Add(g);
            consonants.SegmentsRC.Add(s);

            var liquids = services.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(liquids);
            liquids.Name.set_String(analWs, TsStringUtils.MakeString("Sonorants", analWs));
            liquids.SegmentsRC.Add(l);
            liquids.SegmentsRC.Add(g);

            var entry = services.GetInstance<ILexEntryFactory>().Create();
            var lex = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lex;
            lex.Form.set_String(vernWs, TsStringUtils.MakeString("λογος", vernWs));
        });

        using (var reader = BaselineReadCache.Open(file))
        {
            var classes = FormSegmentation.Classes(reader.Cache);
            Assert.True(classes.HasVowels);
            Assert.True(classes.HasConsonants);
            Assert.Contains("ο", classes.Vowels);
            Assert.Contains("λ", classes.Consonants);
            Assert.Equal(["γ", "λ"], classes.Groups[0].Order(StringComparer.Ordinal));
            Assert.Equal("CVCVC", SIL.Motif.Contract.Query.FormShape.Get("λογος", SIL.Motif.Contract.Query.FormShape.Index([]), "shape", classes));
        }

        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(null, "entries", "file:" + file, null, "lexeme-form,shape,syllables", Limit: 50),
            TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var row = Assert.Single(outcome.Value!["rows"]!.AsArray().OfType<JsonObject>(),
            r => r["lexemeForm"]?.GetValue<string>() == "λογος");
        Assert.Equal("CVCVC", row["shape"]!.GetValue<string>());
        Assert.Equal(2, row["syllables"]!.GetValue<long>());
    }

    [Fact]
    public void FallsBackToSyllabicFeatureWhenNoVowelNaturalClassExists()
    {
        var file = SeedProject((cache, _, set, analWs, vernWs) =>
        {
            var services = cache.ServiceLocator;
            var system = cache.LangProject.PhFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var syllabic = services.GetInstance<IFsClosedFeatureFactory>().Create();
            system.FeaturesOC.Add(syllabic);
            syllabic.Name.set_String(analWs, TsStringUtils.MakeString("syllabic", analWs));
            var plus = services.GetInstance<IFsSymFeatValFactory>().Create();
            syllabic.ValuesOC.Add(plus);
            plus.Abbreviation.set_String(analWs, TsStringUtils.MakeString("+", analWs));
            var minus = services.GetInstance<IFsSymFeatValFactory>().Create();
            syllabic.ValuesOC.Add(minus);
            minus.Abbreviation.set_String(analWs, TsStringUtils.MakeString("-", analWs));

            void Mark(IPhPhoneme p, IFsSymFeatVal value)
            {
                p.FeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                p.FeaturesOA.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = syllabic;
                spec.ValueRA = value;
            }

            Mark(AddPhoneme(cache, set, analWs, vernWs, "cyr-o", "о"), plus);
            Mark(AddPhoneme(cache, set, analWs, vernWs, "cyr-m", "м"), minus);
        });

        using var reader = BaselineReadCache.Open(file);
        var classes = FormSegmentation.Classes(reader.Cache);
        Assert.Equal(["о"], classes.Vowels);
        Assert.Equal(["м"], classes.Consonants);
        Assert.Equal("CVC", SIL.Motif.Contract.Query.FormShape.Get("мом", SIL.Motif.Contract.Query.FormShape.Index([]), "shape", classes));
    }

    [Fact]
    public void FallsBackToBasicIpaSymbolWhenNoNaturalClassOrFeatureExists()
    {
        var file = SeedProject((cache, _, set, analWs, vernWs) =>
        {
            AddPhoneme(cache, set, analWs, vernWs, "des-v", "\U00010400", "iː");
            AddPhoneme(cache, set, analWs, vernWs, "des-c", "\U00010412", "p");
        });

        using var reader = BaselineReadCache.Open(file);
        var classes = FormSegmentation.Classes(reader.Cache);
        Assert.Equal(["\U00010400"], classes.Vowels);
        Assert.Equal(["\U00010412"], classes.Consonants);
        Assert.Equal("CVC", SIL.Motif.Contract.Query.FormShape.Get("\U00010412\U00010400\U00010412",
            SIL.Motif.Contract.Query.FormShape.Index([]), "shape", classes));
    }
}
