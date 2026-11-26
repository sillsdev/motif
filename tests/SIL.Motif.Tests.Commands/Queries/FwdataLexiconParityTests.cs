using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The streaming reader of the project file gives the catalog and the form lookup LibLCM gives; LibLCM is the oracle here only.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class FwdataLexiconParityTests(PristineProjectFixture pristine)
{
    // Set to a folder of read-only copies of lane projects to check them too.
    private const string RealProjects = "MOTIF_FWDATA_PARITY_DIR";

    private string Synthetic()
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        var vern = cache.DefaultVernWs;
        var anal = cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var types = services.GetInstance<IMoMorphTypeRepository>();
            ILexEntry Entry(string form, Guid type, bool affix, string? citation = null)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                IMoForm lexeme = affix ? services.GetInstance<IMoAffixAllomorphFactory>().Create() : services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = types.GetObject(type);
                lexeme.Form.set_String(vern, form);
                if (citation is not null) entry.CitationForm.set_String(vern, citation);
                return entry;
            }
            ILexSense Sense(ILexEntry entry, IMoMorphSynAnalysis? msa, string? gloss, int ws)
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                if (msa is not null) sense.MorphoSyntaxAnalysisRA = msa;
                if (gloss is not null) sense.Gloss.set_String(ws, TsStringUtils.MakeString(gloss, ws));
                return sense;
            }
            services.WritingSystemManager.GetOrSet("fr", out var french);
            cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Add(french);
            var other = Entry("lu", MoMorphTypeTags.kguidMorphStem, false);
            var otherMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            other.MorphoSyntaxAnalysesOC.Add(otherMsa);
            Sense(other, otherMsa, "lune", french.Handle);
            var stem = Entry("kaon", MoMorphTypeTags.kguidMorphStem, false);
            var stemMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            stem.MorphoSyntaxAnalysesOC.Add(stemMsa);
            Sense(stem, stemMsa, "eat é", anal);
            var homograph = Entry("kaon", MoMorphTypeTags.kguidMorphStem, false);
            var homographMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            homograph.MorphoSyntaxAnalysesOC.Add(homographMsa);
            Sense(homograph, homographMsa, "fire", anal);
            var cited = Entry("laba", MoMorphTypeTags.kguidMorphStem, false, "Laba");
            var citedMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            cited.MorphoSyntaxAnalysesOC.Add(citedMsa);
            Sense(cited, citedMsa, "wash", vern);
            var suffix = Entry("-an", MoMorphTypeTags.kguidMorphSuffix, true);
            var alternate = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            suffix.AlternateFormsOS.Add(alternate);
            alternate.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            alternate.Form.set_String(vern, "-han");
            var inflected = services.GetInstance<IMoInflAffMsaFactory>().Create();
            var derived = services.GetInstance<IMoDerivAffMsaFactory>().Create();
            suffix.MorphoSyntaxAnalysesOC.Add(inflected);
            suffix.MorphoSyntaxAnalysesOC.Add(derived);
            Sense(suffix, derived, "nominal", anal);
            Sense(suffix, inflected, "plural", anal);
            var prefix = Entry("pa-", MoMorphTypeTags.kguidMorphPrefix, true);
            var prefixMsa = services.GetInstance<IMoUnclassifiedAffixMsaFactory>().Create();
            prefix.MorphoSyntaxAnalysesOC.Add(prefixMsa);
            var noSense = Entry("mu", MoMorphTypeTags.kguidMorphStem, false);
            noSense.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            var unused = Entry("ba", MoMorphTypeTags.kguidMorphStem, false);
            unused.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            unused.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            Sense(unused, null, "first sense", anal);
        });
        new FwDataProjectLoader().Save(cache);
        return cache.ProjectId.Path;
    }

    [Fact]
    public void ASyntheticProjectReadsAsLibLcmReadsIt() => AssertParity(Synthetic());

    [Fact]
    public void TheLaneProjectsReadAsLibLcmReadsThem()
    {
        var folder = Environment.GetEnvironmentVariable(RealProjects);
        if (string.IsNullOrEmpty(folder)) return;
        foreach (var path in Directory.EnumerateFiles(folder, "*.fwdata")) AssertParity(path);
    }

    // LibLCM's reading of the same lexicon, the oracle.
    private static MorphCatalog FromProject(LcmCache cache) => MorphCatalog.From(
        from entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
        from msa in entry.MorphoSyntaxAnalysesOC
        select (msa.Guid.ToString("D"), entry.Guid.ToString("D"), msa.ClassName switch
        {
            "MoStemMsa" => MorphKinds.Stem,
            "MoDerivAffMsa" => MorphKinds.Derivational,
            "MoInflAffMsa" => MorphKinds.Inflectional,
            _ => MorphKinds.Affix,
        }, GlossOf(entry, msa)));

    private static string? GlossOf(ILexEntry entry, IMoMorphSynAnalysis msa)
    {
        var sense = entry.SensesOS.FirstOrDefault(candidate => candidate.MorphoSyntaxAnalysisRA == msa) ?? entry.SensesOS.FirstOrDefault();
        var text = sense?.Gloss?.BestAnalysisAlternative?.Text;
        return string.IsNullOrWhiteSpace(text) || text == "***" ? null : text;
    }

    private static void AssertParity(string path)
    {
        var streamed = MorphCatalog.FromFwdata(path, withForms: true);
        using var read = BaselineReadCache.Open(path);
        var oracle = FromProject(read.Cache);
        var entries = read.Cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().ToList();
        Assert.Equal(oracle.Analyses, streamed.Analyses);
        Assert.True(streamed.Analyses > 0);
        var specs = new List<string>();
        foreach (var entry in entries)
        {
            var id = entry.Guid.ToString("D");
            Assert.True(streamed.HasEntry(id));
            foreach (var msa in entry.MorphoSyntaxAnalysesOC)
            {
                Assert.Equal(oracle.Of(msa.Guid.ToString("D")), streamed.Of(msa.Guid.ToString("D")));
                specs.Add(id + ":" + msa.Guid.ToString("D"));
                specs.Add(msa.Guid.ToString("D"));
            }
            specs.Add(id);
            specs.Add("entry-not-an-entry");
            if (entry.HeadWord?.Text is { } head) specs.Add(head);
            foreach (var form in entry.AllAllomorphs)
                foreach (var ws in form.Form.AvailableWritingSystemIds)
                    if (form.Form.get_String(ws)?.Text is { Length: > 0 } text) specs.Add(text.Normalize(NormalizationForm.FormC));
        }
        var forms = streamed.Forms!;
        var byGuid = forms.Entries.ToDictionary(entry => entry.Guid);
        foreach (var entry in entries) Assert.Equal(entry.HeadWord?.Text ?? entry.Guid.ToString("D"), byGuid[entry.Guid.ToString("D")].HeadWord);
        foreach (var spec in specs.Distinct())
            foreach (var asRoot in new[] { true, false })
            {
                var want = FormsMorphemeResolver.Resolve(read.Cache, spec, asRoot);
                var got = forms.Resolve(spec, asRoot);
                Assert.Equal(want.Morpheme, got.Morpheme);
                Assert.Equal(want.Refusal?.Code, got.Refusal?.Code);
                Assert.Equal(want.Refusal?.Message, got.Refusal?.Message);
            }
    }
}
