using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The stub column of entries and its parity with the streaming lexicon reader (#858).</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class StubEntryQueryTests(PristineProjectFixture pristine)
{
    private sealed record Seeded(
        string File,
        string BareStub,
        string BlankStub,
        string Glossed,
        string Defined,
        string SubsenseGlossed,
        string WithPos,
        string WithClass,
        string WithFeatures,
        string WithException,
        string Affix,
        string Variant,
        string ComplexForm);

    private static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;

    private Seeded Seed()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, cacheLease);
        var services = cache.ServiceLocator;
        Seeded result = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var morphTypes = services.GetInstance<IMoMorphTypeRepository>();
            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(cache.DefaultAnalWs, "StubTestNoun");
            var inflClass = services.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(inflClass);
            inflClass.Name.set_String(cache.DefaultAnalWs, "StubTestClass");
            var prodRestrictList = cache.LangProject.MorphologicalDataOA.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var exc = services.GetInstance<ICmPossibilityFactory>().Create();
            prodRestrictList.PossibilitiesOS.Add(exc);
            exc.Name.set_String(cache.DefaultAnalWs, "StubTestExc");

            var featSystem = cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
            var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
            featSystem.FeaturesOC.Add(feature);
            feature.Name.set_String(cache.DefaultAnalWs, "StubTestFeat");
            var featVal = services.GetInstance<IFsSymFeatValFactory>().Create();
            feature.ValuesOC.Add(featVal);
            featVal.Name.set_String(cache.DefaultAnalWs, "SG");

            var complexList = cache.LangProject.LexDbOA.ComplexEntryTypesOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var complexType = services.GetInstance<ILexEntryTypeFactory>().Create();
            complexList.PossibilitiesOS.Add(complexType);
            complexType.Name.set_String(cache.DefaultAnalWs, "StubTestDerivative");

            ILexEntry Stem(string form)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphStem);
                lexeme.Form.set_String(cache.DefaultVernWs, form);
                return entry;
            }

            IMoStemMsa StemMsa(ILexEntry entry)
            {
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                return msa;
            }

            var bareStub = Stem("stubbare");
            StemMsa(bareStub);

            var blankStub = Stem("stubblank");
            var blankMsa = StemMsa(blankStub);
            var blankSense = services.GetInstance<ILexSenseFactory>().Create();
            blankStub.SensesOS.Add(blankSense);
            blankSense.MorphoSyntaxAnalysisRA = blankMsa;
            blankSense.Gloss.set_String(cache.DefaultAnalWs, "   ");
            blankMsa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();

            var glossed = Stem("realglossed");
            var glossedMsa = StemMsa(glossed);
            var glossedSense = services.GetInstance<ILexSenseFactory>().Create();
            glossed.SensesOS.Add(glossedSense);
            glossedSense.MorphoSyntaxAnalysisRA = glossedMsa;
            glossedSense.Gloss.set_String(cache.DefaultAnalWs, "house");

            var defined = Stem("realdefined");
            var definedMsa = StemMsa(defined);
            var definedSense = services.GetInstance<ILexSenseFactory>().Create();
            defined.SensesOS.Add(definedSense);
            definedSense.MorphoSyntaxAnalysisRA = definedMsa;
            definedSense.Definition.set_String(cache.DefaultAnalWs, "a dwelling");

            var subsenseGlossed = Stem("realsubsense");
            var subMsa = StemMsa(subsenseGlossed);
            var parentSense = services.GetInstance<ILexSenseFactory>().Create();
            subsenseGlossed.SensesOS.Add(parentSense);
            parentSense.MorphoSyntaxAnalysisRA = subMsa;
            var childSense = services.GetInstance<ILexSenseFactory>().Create();
            parentSense.SensesOS.Add(childSense);
            childSense.Gloss.set_String(cache.DefaultAnalWs, "subgloss");

            var withPos = Stem("realpos");
            StemMsa(withPos).PartOfSpeechRA = pos;

            var withClass = Stem("realclass");
            StemMsa(withClass).InflectionClassRA = inflClass;

            var withFeatures = Stem("realfeatures");
            var featStruc = services.GetInstance<IFsFeatStrucFactory>().Create();
            StemMsa(withFeatures).MsFeaturesOA = featStruc;
            var closed = services.GetInstance<IFsClosedValueFactory>().Create();
            featStruc.FeatureSpecsOC.Add(closed);
            closed.FeatureRA = feature;
            closed.ValueRA = featVal;

            var withException = Stem("realexc");
            StemMsa(withException).ProdRestrictRC.Add(exc);

            var affix = services.GetInstance<ILexEntryFactory>().Create();
            var affixForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            affix.LexemeFormOA = affixForm;
            affixForm.MorphTypeRA = morphTypes.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            affixForm.Form.set_String(cache.DefaultVernWs, "zz");
            affix.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoInflAffMsaFactory>().Create());

            var variant = Stem("realvariant");
            StemMsa(variant);
            var variantRef = services.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(variantRef);
            variantRef.RefType = LexEntryRefTags.krtVariant;
            variantRef.ComponentLexemesRS.Add(glossed);

            var complexForm = Stem("realcomplex");
            StemMsa(complexForm);
            var complexRef = services.GetInstance<ILexEntryRefFactory>().Create();
            complexForm.EntryRefsOS.Add(complexRef);
            complexRef.RefType = LexEntryRefTags.krtComplexForm;
            complexRef.ComplexEntryTypesRS.Add(complexType);
            complexRef.ComponentLexemesRS.Add(glossed);

            result = new Seeded(
                file,
                Id(bareStub), Id(blankStub), Id(glossed), Id(defined), Id(subsenseGlossed),
                Id(withPos), Id(withClass), Id(withFeatures), Id(withException),
                Id(affix), Id(variant), Id(complexForm));
        });
        loader.Save(cache);
        return result;
    }

    private static JsonObject Read(string file, string? where, string? select = "id,headword,stub", string? group = null)
    {
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest(null, "entries", "file:" + file, where, select, Group: group, Limit: 200), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void StubColumnMatchesExpectedEntriesIsOmittedFromDefaultsAndMatchesFwdataLexicon()
    {
        var seeded = Seed();

        // Default rows omit stub.
        var defaultRow = Read(seeded.File, $"id is {seeded.BareStub}", select: null)["rows"]!.AsArray()[0]!.AsObject();
        Assert.False(defaultRow.ContainsKey("stub"));

        var allRows = Read(seeded.File, null)["rows"]!.AsArray().Select(row => row!.AsObject()).ToList();
        var byId = allRows.ToDictionary(row => row["id"]!.GetValue<string>(), row => row["stub"]!.GetValue<bool>(), StringComparer.Ordinal);
        Assert.True(byId[seeded.BareStub]);
        Assert.True(byId[seeded.BlankStub]);
        foreach (var nonStub in new[]
                 {
                     seeded.Glossed, seeded.Defined, seeded.SubsenseGlossed,
                     seeded.WithPos, seeded.WithClass, seeded.WithFeatures,
                     seeded.WithException, seeded.Affix, seeded.Variant, seeded.ComplexForm,
                 })
            Assert.False(byId[nonStub], $"Expected entry {nonStub} to be non-stub.");

        var filtered = Read(seeded.File, "stub is true", "id")["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(seeded.BareStub, filtered);
        Assert.Contains(seeded.BlankStub, filtered);
        Assert.DoesNotContain(seeded.Glossed, filtered);
        Assert.DoesNotContain(seeded.Defined, filtered);
        Assert.DoesNotContain(seeded.SubsenseGlossed, filtered);
        Assert.DoesNotContain(seeded.WithPos, filtered);
        Assert.DoesNotContain(seeded.Variant, filtered);
        Assert.DoesNotContain(seeded.ComplexForm, filtered);

        var groups = Read(seeded.File, null, select: null, group: "stub")["groups"]!.AsArray()
            .ToDictionary(g => g!["stub"]!.GetValue<string>(), g => g!["count"]!.GetValue<int>(), StringComparer.Ordinal);
        Assert.Equal(filtered.Count, groups["true"]);
        Assert.Equal(allRows.Count - filtered.Count, groups["false"]);

        // Parity: FwdataLexicon agrees with LexiconSubjectReaders on every entry that owns an MSA.
        var streaming = FwdataLexicon.Read(seeded.File, withForms: false).Analyses
            .GroupBy(row => CanonicalId.FromGuid(Guid.Parse(row.Entry)).Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().IsStub, StringComparer.Ordinal);
        Assert.NotEmpty(streaming);
        foreach (var (entryId, isStub) in streaming)
            Assert.Equal(byId[entryId], isStub);
    }

    [Fact]
    public void StubFilterReturnsZeroRowsWhenProjectHasNoStubs()
    {
        var file = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(file)!)
        using (var cache = loader.LoadCacheForWrite(file, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var pos = cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.FirstOrDefault()
                    ?? cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
                if (pos.Owner is null)
                {
                    cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
                    pos.Name.set_String(cache.DefaultAnalWs, "Noun");
                }
                foreach (var entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances())
                {
                    var isVariant = entry.EntryRefsOS.Any(r => r.RefType == LexEntryRefTags.krtVariant);
                    if (isVariant) continue;
                    var sense = entry.AllSenses.FirstOrDefault() ?? cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                    if (sense.Owner is null) entry.SensesOS.Add(sense);
                    sense.Gloss.set_String(cache.DefaultAnalWs, "glossed");
                }
            });
            loader.Save(cache);
        }

        var stubs = Read(file, "stub is true", "id")["rows"]!.AsArray();
        Assert.Empty(stubs);
        var grouped = Read(file, null, select: null, group: "stub")["groups"]!.AsArray();
        Assert.DoesNotContain(grouped, g => g!["stub"]!.GetValue<string>() == "true");
    }
}
