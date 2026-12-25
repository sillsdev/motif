using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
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

    [Fact]
    public void StripsLeadingStressMarksAndCaseFoldsBasicIpaSymbol()
    {
        var file = SeedProject((cache, _, set, analWs, vernWs) =>
        {
            AddPhoneme(cache, set, analWs, vernWs, "v-prim", "α", "ˈa");
            AddPhoneme(cache, set, analWs, vernWs, "v-sec", "ε", "ˌe");
            AddPhoneme(cache, set, analWs, vernWs, "v-upper", "ο", "ˈA");
            AddPhoneme(cache, set, analWs, vernWs, "c-prim", "λ", "ˈp");
        });

        using var reader = BaselineReadCache.Open(file);
        var classes = FormSegmentation.Classes(reader.Cache);
        Assert.Equal(["α", "ε", "ο"], classes.Vowels.Order(StringComparer.Ordinal));
        Assert.Equal(["λ"], classes.Consonants);
        Assert.Equal("VCVC", FormShape.Get("αλολ", FormShape.Index([]), "shape", classes));
    }

    [Fact]
    public void FormsQueryCommandLoadsSegmentClassesForEvidenceAndSplitQueries()
    {
        var splitQuery = new QueryRecord(QuerySources.Stems, [], [], Score: ["split"]);
        var evidenceQuery = new QueryRecord(QuerySources.Stems, [new("category", "is", "V")], [], Evidence: true);
        var exceptionsQuery = new QueryRecord(QuerySources.Stems, [], [], Exceptions: [new("category", "is", "V")]);
        var contextQuery = new QueryRecord(QuerySources.Stems, [], [], Context: [new("category", "is", "V")]);
        Assert.True(FormsQueryCommand.NeedsSegmentClasses(splitQuery));
        Assert.True(FormsQueryCommand.NeedsSegmentClasses(evidenceQuery));
        Assert.True(FormsQueryCommand.NeedsSegmentClasses(exceptionsQuery));
        Assert.True(FormsQueryCommand.NeedsSegmentClasses(contextQuery));

        var root = SIL.Motif.Host.MachineScope.Scratch(nameof(FormSegmentationClassesTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var fixture = new SIL.Motif.Tests.Commands.TrialsTests.ProjectFixture(root);
            var record = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
            var seeded = SeedProject((cache, data, set, analWs, vernWs) =>
            {
                var services = cache.ServiceLocator;
                var a = AddPhoneme(cache, set, analWs, vernWs, "alpha", "α");
                var o = AddPhoneme(cache, set, analWs, vernWs, "omicron", "ο");
                var l = AddPhoneme(cache, set, analWs, vernWs, "lambda", "λ");
                var s = AddPhoneme(cache, set, analWs, vernWs, "sigma", "σ");
                var vowels = services.GetInstance<IPhNCSegmentsFactory>().Create();
                data.NaturalClassesOS.Add(vowels);
                vowels.Name.set_String(analWs, TsStringUtils.MakeString("Vowels", analWs));
                vowels.Abbreviation.set_String(analWs, TsStringUtils.MakeString("V", analWs));
                vowels.SegmentsRC.Add(a);
                vowels.SegmentsRC.Add(o);
                var consonants = services.GetInstance<IPhNCSegmentsFactory>().Create();
                data.NaturalClassesOS.Add(consonants);
                consonants.Name.set_String(analWs, TsStringUtils.MakeString("Consonants", analWs));
                consonants.Abbreviation.set_String(analWs, TsStringUtils.MakeString("C", analWs));
                consonants.SegmentsRC.Add(l);
                consonants.SegmentsRC.Add(s);
            });
            Directory.CreateDirectory(Path.GetDirectoryName(record.FwDataPath)!);
            File.Copy(seeded, record.FwDataPath, overwrite: true);

            QueryRow Stem(string id, string form) => new(id, [[form], ["e-" + id], ["V"], [], ["g"], ["1"], ["0"]]);
            string V(int bit) => bit == 0 ? "α" : "ο";
            string C(int bit) => bit == 0 ? "λ" : "σ";
            var deviants = Enumerable.Range(0, 20).Select(i => Stem($"d{i}", V(i & 1) + C((i >> 1) & 1) + V((i >> 2) & 1) + C((i >> 3) & 1) + V((i >> 4) & 1))).ToList();
            var others = Enumerable.Range(0, 20).Select(i => Stem($"o{i}", C(i & 1) + V((i >> 1) & 1) + C((i >> 2) & 1) + V((i >> 3) & 1) + C((i >> 4) & 1))).ToList();
            var snapshot = new QueryFactsReader.Snapshot([], [], 0, [.. deviants, .. others], [], []);
            using (var connection = fixture.Database.OpenConnection())
            using (var transaction = connection.BeginTransaction())
            {
                QuerySnapshotStore.Replace(connection, transaction, new("trial", "grammar", "bundle", "ws", snapshot));
                transaction.Commit();
            }

            // Split and evidence judge shape/syllables; Greek vowels {α, ο} split VCVCV/3 from CVCVC/2.
            var splitOutcome = FormsQueryCommand.Run(
                new(fixture.Project.FullFwDataPath, "1.0",
                    new QueryRecord(QuerySources.Stems, [], [], Score: ["split"],
                        Exceptions: [new("id", "in", string.Join(',', deviants.Select(d => d.Id)))])),
                TestActors.Person);
            Assert.True(splitOutcome.Succeeded, splitOutcome.Refusal?.Message);
            var splitContexts = splitOutcome.Value!.Result.Scores!.Single(s => s.Scorer == "split").Contexts!;
            Assert.DoesNotContain(splitContexts, c => c.Column == "shape" && c.Value == "CCCCC");
            Assert.Contains(splitContexts, c => c.Column == "shape" && c.Value == "VCVCV");
            Assert.Contains(splitContexts, c => c.Column == "syllables" && c.Value == "3");

            var evidenceOutcome = FormsQueryCommand.Run(
                new(fixture.Project.FullFwDataPath, "1.0",
                    new QueryRecord(QuerySources.Stems, [], [], Evidence: true, Members: [.. deviants.Select(d => d.Id)])),
                TestActors.Person);
            Assert.True(evidenceOutcome.Succeeded, evidenceOutcome.Refusal?.Message);
            var evidenceContexts = evidenceOutcome.Value!.Result.Evidence!.Shared;
            Assert.DoesNotContain(evidenceContexts, c => c.Column == "shape" && c.Value == "CCCCC");
            Assert.Contains(evidenceContexts, c => c.Column == "shape" && c.Value == "VCVCV");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
