using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Queries;

/// <summary>
/// Advisory translation-readiness coverage checks run by <c>grammar check</c>.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class TranslationReadinessSweepTests(PristineProjectFixture pristine)
{
    [Fact]
    public void CleanGrammarReportsFullCoverageAndNoGaps()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ClearEntriesAndFeatures(cache);
            var en = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;

            var noun = AddPos(cache, "Noun", "Noun");
            var verb = AddPos(cache, "Verb", "Verb");

            var number = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(number);
            var sg = AddFeatureValue(cache, number, "SG", "singular", catalogSourceId: "sg");
            AddFeatureValue(cache, number, "3.PL", "third plural", catalogSourceId: null);

            AddStem(cache, "kora", "dog", null, noun, en, vern);

            var inflEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var inflForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            inflEntry.LexemeFormOA = inflForm;
            inflForm.Form.set_String(vern, "-s");
            var inflMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            inflEntry.MorphoSyntaxAnalysesOC.Add(inflMsa);
            inflMsa.PartOfSpeechRA = noun;
            var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            inflMsa.InflFeatsOA = fs;
            var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
            fs.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = number;
            spec.ValueRA = sg;
            var inflSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            inflEntry.SensesOS.Add(inflSense);
            inflSense.MorphoSyntaxAnalysisRA = inflMsa;
            inflSense.Gloss.set_String(en, "PL");

            var derivEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var derivForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            derivEntry.LexemeFormOA = derivForm;
            derivForm.Form.set_String(vern, "-er");
            var derivMsa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            derivEntry.MorphoSyntaxAnalysesOC.Add(derivMsa);
            derivMsa.FromPartOfSpeechRA = verb;
            derivMsa.ToPartOfSpeechRA = noun;
            var derivSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            derivEntry.SensesOS.Add(derivSense);
            derivSense.MorphoSyntaxAnalysisRA = derivMsa;
            derivSense.Gloss.set_String(en, "NMLZ");
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(2, report.InflectionFeatures.TotalFeatureValues);
        Assert.Equal(2, report.InflectionFeatures.MappedFeatureValues);
        Assert.Equal(1, report.InflectionFeatures.MappedByCatalogSourceId);
        Assert.Equal(1, report.InflectionFeatures.MappedByLeipzig);
        Assert.Equal(100.0, report.InflectionFeatures.CoveragePercent);
        Assert.Empty(report.InflectionFeatures.TopUnmappedTags);
        Assert.Equal(1, report.InflectionFeatures.TotalInflectionalMsas);
        Assert.Equal(1, report.InflectionFeatures.InflectionalMsasWithGlossOrFeatures);

        Assert.Equal(1, report.DerivationalTransitions.Total);
        Assert.Equal(1, report.DerivationalTransitions.Complete);
        Assert.Equal(0, report.DerivationalTransitions.MissingFromPos);
        Assert.Equal(0, report.DerivationalTransitions.MissingToPos);
        Assert.Equal(0, report.DerivationalTransitions.MissingEnglishGloss);
        Assert.Empty(report.DerivationalTransitions.Flagged);

        Assert.Equal(1, report.Stems.Total);
        Assert.Equal(0, report.Stems.MissingEnglishGlossOrDefinition);
        Assert.Equal(0, report.Stems.MissingStandardPosCatalogSourceId);
        Assert.Equal(100.0, report.Stems.EnglishGlossCoveragePercent);
        Assert.Equal(100.0, report.Stems.PosCatalogSourceIdCoveragePercent);
    }

    [Fact]
    public void MissingCatalogIdsDerivationalEndpointsAndStemGlossesAreReported()
    {
        using var cache = pristine.NewScratch();
        var frWs = 0;

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.ServiceLocator.WritingSystemManager.GetOrSet("fr", out var added);
            cache.ServiceLocator.WritingSystems.AddToCurrentAnalysisWritingSystems(added);
            frWs = added.Handle;
            ClearEntriesAndFeatures(cache);
            var en = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;

            var nounWithId = AddPos(cache, "Noun", "Noun");
            var customPos = AddPos(cache, "CustomPos", catalogSourceId: null);

            var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
            AddFeatureValue(cache, feature, "PL.", "plural", catalogSourceId: null);
            AddFeatureValue(cache, feature, "fooCustom", "custom one", catalogSourceId: null);
            AddFeatureValue(cache, feature, "fooCustom", "custom two", catalogSourceId: null);
            AddFeatureValue(cache, feature, "barCustom", "custom three", catalogSourceId: null);

            // Bare inflectional MSA with neither features nor English gloss.
            var bareInflEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var bareInflMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            bareInflEntry.MorphoSyntaxAnalysesOC.Add(bareInflMsa);
            bareInflMsa.PartOfSpeechRA = nounWithId;

            // Derivational MSA missing ToPartOfSpeech and English gloss (only French gloss).
            var derivEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var derivForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            derivEntry.LexemeFormOA = derivForm;
            derivForm.Form.set_String(vern, "-zz");
            var derivMsa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            derivEntry.MorphoSyntaxAnalysesOC.Add(derivMsa);
            derivMsa.FromPartOfSpeechRA = nounWithId;
            var derivSense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            derivEntry.SensesOS.Add(derivSense);
            derivSense.MorphoSyntaxAnalysisRA = derivMsa;
            derivSense.Gloss.set_String(frWs, "nom");

            // Derivational MSA missing FromPartOfSpeech only.
            var deriv2Entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var deriv2Msa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            deriv2Entry.MorphoSyntaxAnalysesOC.Add(deriv2Msa);
            deriv2Msa.ToPartOfSpeechRA = nounWithId;
            var deriv2Sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            deriv2Entry.SensesOS.Add(deriv2Sense);
            deriv2Sense.MorphoSyntaxAnalysisRA = deriv2Msa;
            deriv2Sense.Gloss.set_String(en, "CAUS");

            // Stem 1: has English definition (no gloss) and standard POS CatalogSourceId -> covered.
            AddStem(cache, "tala", null, "a tree", nounWithId, en, vern);
            // Stem 2: French gloss only and custom POS without CatalogSourceId -> missing both.
            var stem2 = AddStem(cache, "muna", null, null, customPos, en, vern);
            stem2.SensesOS[0].Gloss.set_String(frWs, "eau");
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(4, report.InflectionFeatures.TotalFeatureValues);
        Assert.Equal(1, report.InflectionFeatures.MappedFeatureValues);
        Assert.Equal(0, report.InflectionFeatures.MappedByCatalogSourceId);
        Assert.Equal(1, report.InflectionFeatures.MappedByLeipzig);
        Assert.Equal(25.0, report.InflectionFeatures.CoveragePercent);
        Assert.Equal(2, report.InflectionFeatures.TopUnmappedTags.Count);
        Assert.Equal("fooCustom", report.InflectionFeatures.TopUnmappedTags[0].Tag);
        Assert.Equal(2, report.InflectionFeatures.TopUnmappedTags[0].Count);
        Assert.Equal("barCustom", report.InflectionFeatures.TopUnmappedTags[1].Tag);
        Assert.Equal(1, report.InflectionFeatures.TopUnmappedTags[1].Count);
        Assert.Equal(1, report.InflectionFeatures.TotalInflectionalMsas);
        Assert.Equal(0, report.InflectionFeatures.InflectionalMsasWithGlossOrFeatures);

        Assert.Equal(2, report.DerivationalTransitions.Total);
        Assert.Equal(0, report.DerivationalTransitions.Complete);
        Assert.Equal(1, report.DerivationalTransitions.MissingFromPos);
        Assert.Equal(1, report.DerivationalTransitions.MissingToPos);
        Assert.Equal(1, report.DerivationalTransitions.MissingEnglishGloss);
        Assert.Equal(2, report.DerivationalTransitions.Flagged.Count);
        Assert.Contains(report.DerivationalTransitions.Flagged,
            gap => gap.Missing.Contains("ToPartOfSpeech") && gap.Missing.Contains("EnglishGloss"));
        Assert.Contains(report.DerivationalTransitions.Flagged,
            gap => gap.Missing.SequenceEqual(["FromPartOfSpeech"]));

        Assert.Equal(2, report.Stems.Total);
        Assert.Equal(1, report.Stems.MissingEnglishGlossOrDefinition);
        Assert.Equal(1, report.Stems.MissingStandardPosCatalogSourceId);
        Assert.Equal(50.0, report.Stems.EnglishGlossCoveragePercent);
        Assert.Equal(50.0, report.Stems.PosCatalogSourceIdCoveragePercent);
    }

    [Fact]
    public void EmptyLexiconReturnsZeroCountsAndNullPercentages()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => ClearEntriesAndFeatures(cache));

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(0, report.InflectionFeatures.TotalFeatureValues);
        Assert.Null(report.InflectionFeatures.CoveragePercent);
        Assert.Empty(report.InflectionFeatures.TopUnmappedTags);
        Assert.Equal(0, report.DerivationalTransitions.Total);
        Assert.Equal(0, report.Stems.Total);
        Assert.Null(report.Stems.EnglishGlossCoveragePercent);
        Assert.Null(report.Stems.PosCatalogSourceIdCoveragePercent);
    }

    [Fact]
    public void SubsensesSupplyEnglishGlossesAndMsaLinks()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ClearEntriesAndFeatures(cache);
            var en = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;

            var noun = AddPos(cache, "Noun", "Noun");
            var verb = AddPos(cache, "Verb", "Verb");

            // Stem whose top-level sense lacks English gloss/definition, covered by a subsense.
            var stem = AddStem(cache, "kora", null, null, noun, en, vern);
            var stemSub = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            stem.SensesOS[0].SensesOS.Add(stemSub);
            stemSub.MorphoSyntaxAnalysisRA = stem.SensesOS[0].MorphoSyntaxAnalysisRA;
            stemSub.Gloss.set_String(en, "dog");

            // Inflectional affix MSA without InflFeats, linked with an English gloss only on a subsense.
            var inflEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var inflMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            inflEntry.MorphoSyntaxAnalysesOC.Add(inflMsa);
            inflMsa.PartOfSpeechRA = noun;
            var inflParent = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            inflEntry.SensesOS.Add(inflParent);
            var inflSub = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            inflParent.SensesOS.Add(inflSub);
            inflSub.MorphoSyntaxAnalysisRA = inflMsa;
            inflSub.Gloss.set_String(en, "PL");

            // Derivational affix MSA linked with an English gloss only on a subsense.
            var derivEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var derivMsa = cache.ServiceLocator.GetInstance<IMoDerivAffMsaFactory>().Create();
            derivEntry.MorphoSyntaxAnalysesOC.Add(derivMsa);
            derivMsa.FromPartOfSpeechRA = verb;
            derivMsa.ToPartOfSpeechRA = noun;
            var derivParent = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            derivEntry.SensesOS.Add(derivParent);
            var derivSub = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            derivParent.SensesOS.Add(derivSub);
            derivSub.MorphoSyntaxAnalysisRA = derivMsa;
            derivSub.Gloss.set_String(en, "NMLZ");
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(1, report.Stems.Total);
        Assert.Equal(0, report.Stems.MissingEnglishGlossOrDefinition);
        Assert.Equal(100.0, report.Stems.EnglishGlossCoveragePercent);

        Assert.Equal(1, report.InflectionFeatures.TotalInflectionalMsas);
        Assert.Equal(1, report.InflectionFeatures.InflectionalMsasWithGlossOrFeatures);

        Assert.Equal(1, report.DerivationalTransitions.Total);
        Assert.Equal(1, report.DerivationalTransitions.Complete);
        Assert.Equal(0, report.DerivationalTransitions.MissingEnglishGloss);
        Assert.Empty(report.DerivationalTransitions.Flagged);
    }

    [Fact]
    public void SenselessMsalessVariantEntriesAreExcludedFromStemCounts()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ClearEntriesAndFeatures(cache);
            var en = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;

            var noun = AddPos(cache, "Noun", "Noun");
            var customPos = AddPos(cache, "CustomPos", catalogSourceId: null);

            var mainStem = AddStem(cache, "ng'al", "shine", null, noun, en, vern);

            // RefType=0 (krtVariant) variant entry with no senses and no MSAs -> inherits from mainStem; excluded.
            var variant = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var variantForm = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            variant.LexemeFormOA = variantForm;
            variantForm.Form.set_String(vern, "ng'ar");
            var entryRef = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(entryRef);
            entryRef.RefType = LexEntryRefTags.krtVariant;
            entryRef.ComponentLexemesRS.Add(mainStem);

            // Real stem missing English gloss/definition -> still flagged.
            AddStem(cache, "maji", null, null, noun, en, vern);

            // Real stem missing POS CatalogSourceId -> still flagged.
            AddStem(cache, "kitu", "thing", null, customPos, en, vern);
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(3, report.Stems.Total);
        Assert.Equal(1, report.Stems.MissingEnglishGlossOrDefinition);
        Assert.Equal(1, report.Stems.MissingStandardPosCatalogSourceId);
        Assert.Equal(66.7, report.Stems.EnglishGlossCoveragePercent);
        Assert.Equal(66.7, report.Stems.PosCatalogSourceIdCoveragePercent);
    }

    private static void ClearEntriesAndFeatures(LcmCache cache)
    {
        foreach (var entry in cache.LangProject.LexDbOA.Entries.ToArray())
            entry.Delete();
        if (cache.LangProject.MsFeatureSystemOA is { } ms)
            foreach (var feature in ms.FeaturesOC.ToArray())
                feature.Delete();
    }

    private static IPartOfSpeech AddPos(LcmCache cache, string name, string? catalogSourceId)
    {
        var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
        cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
        pos.Name.set_String(cache.DefaultAnalWs, name);
        if (catalogSourceId is not null) pos.CatalogSourceId = catalogSourceId;
        return pos;
    }

    private static IFsSymFeatVal AddFeatureValue(
        LcmCache cache, IFsClosedFeature feature, string abbr, string name, string? catalogSourceId)
    {
        var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
        feature.ValuesOC.Add(value);
        value.Abbreviation.set_String(cache.DefaultAnalWs, abbr);
        value.Name.set_String(cache.DefaultAnalWs, name);
        if (catalogSourceId is not null) value.CatalogSourceId = catalogSourceId;
        return value;
    }

    private static ILexEntry AddStem(
        LcmCache cache, string form, string? gloss, string? definition, IPartOfSpeech pos, int enWs, int vernWs)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
        var stemForm = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.LexemeFormOA = stemForm;
        stemForm.Form.set_String(vernWs, form);
        var msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        msa.PartOfSpeechRA = pos;
        var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.MorphoSyntaxAnalysisRA = msa;
        if (gloss is not null) sense.Gloss.set_String(enWs, gloss);
        if (definition is not null) sense.Definition.set_String(enWs, TsStringUtils.MakeString(definition, enWs));
        return entry;
    }
}
