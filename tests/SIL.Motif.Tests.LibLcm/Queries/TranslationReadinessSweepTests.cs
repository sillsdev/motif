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
[Collection(LcmCacheParallelCollections.Group3)]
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
            number.CatalogSourceId = "fNum";
            var sg = AddFeatureValue(cache, number, "SG", "singular", catalogSourceId: "vSg");
            AddFeatureValue(cache, number, "3.PL", "third plural", catalogSourceId: null, glossAbbr: "3.PL");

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
        Assert.Equal(1, report.InflectionFeatures.MappedInflectionalMsas);
        Assert.Equal(100.0, report.InflectionFeatures.InflectionalMsaCoveragePercent);

        Assert.NotNull(report.AgreementRoleAmbiguity);
        Assert.Equal(1, report.AgreementRoleAmbiguity.CheckedInflectionalMsas);
        Assert.Equal(0, report.AgreementRoleAmbiguity.AmbiguousCount);
        Assert.Equal(0, report.AgreementRoleAmbiguity.AmbiguousTemplateCount);
        Assert.Empty(report.AgreementRoleAmbiguity.Flagged);

        Assert.Equal(1, report.DerivationalTransitions.Total);
        Assert.Equal(1, report.DerivationalTransitions.Complete);
        Assert.Equal(0, report.DerivationalTransitions.MissingFromPos);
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
            AddFeatureValue(cache, feature, "PL.", "plural", catalogSourceId: null, glossAbbr: "PL.");
            AddFeatureValue(cache, feature, "fooCustom", "custom one", catalogSourceId: null);
            AddFeatureValue(cache, feature, "fooCustom", "custom two", catalogSourceId: null);
            AddFeatureValue(cache, feature, "barCustom", "custom three", catalogSourceId: null);

            // Bare inflectional MSA with neither features nor English gloss.
            var bareInflEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var bareInflMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
            bareInflEntry.MorphoSyntaxAnalysesOC.Add(bareInflMsa);
            bareInflMsa.PartOfSpeechRA = nounWithId;

            // Derivational MSA with an empty To, which is no gap, and no English gloss (only French gloss).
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
        Assert.Equal(1, report.DerivationalTransitions.MissingEnglishGloss);
        Assert.Equal(2, report.DerivationalTransitions.Flagged.Count);
        Assert.Contains(report.DerivationalTransitions.Flagged,
            gap => gap.Missing.SequenceEqual(["EnglishGloss"]));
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

    [Fact]
    public void CatalogPrecedenceAcceptsBantuFeaturesAndRejectsUnknownIdsOrBareAbbreviation()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ClearEntriesAndFeatures(cache);

            var bantu = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(bantu);
            bantu.CatalogSourceId = "fBantuClass";
            // Bantu class feature with non-empty value CatalogSourceId -> mapped by catalog.
            AddFeatureValue(cache, bantu, "c1", "class 1", catalogSourceId: "cls1");
            // Bantu class feature with null value CatalogSourceId -> unmapped.
            AddFeatureValue(cache, bantu, "c2", "class 2", catalogSourceId: null);

            var custom = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(custom);
            // Recognized standalone value CatalogSourceId.
            AddFeatureValue(cache, custom, "x", "plural", catalogSourceId: "vPl");
            // Unrecognized CatalogSourceId without Leipzig GlossAbbreviation -> unmapped.
            AddFeatureValue(cache, custom, "myCustom", "custom", catalogSourceId: "myCustomId");
            // Bare Abbreviation without GlossAbbreviation -> unmapped (PanGloss reads GlossAbbreviation).
            AddFeatureValue(cache, custom, "SG", "singular", catalogSourceId: null);
            // "PAUC" is not recognized by PanGloss std_tags.rs (only "PAUCAL").
            AddFeatureValue(cache, custom, "pauc", "paucal", catalogSourceId: null, glossAbbr: "PAUC");
            AddFeatureValue(cache, custom, "paucal", "paucal full", catalogSourceId: null, glossAbbr: "PAUCAL");
            // Derivational valency ops via GlossAbbreviation -> mapped by Leipzig.
            AddFeatureValue(cache, custom, "appl", "applicative", catalogSourceId: null, glossAbbr: "APPL");
            AddFeatureValue(cache, custom, "caus", "causative", catalogSourceId: null, glossAbbr: "CAUS");
            AddFeatureValue(cache, custom, "refl", "reflexive", catalogSourceId: null, glossAbbr: "REFL");
            AddFeatureValue(cache, custom, "recp", "reciprocal", catalogSourceId: null, glossAbbr: "RECP");
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(11, report.InflectionFeatures.TotalFeatureValues);
        Assert.Equal(2, report.InflectionFeatures.MappedByCatalogSourceId);
        Assert.Equal(5, report.InflectionFeatures.MappedByLeipzig);
        Assert.Equal(7, report.InflectionFeatures.MappedFeatureValues);
        Assert.Equal(63.6, report.InflectionFeatures.CoveragePercent);
        Assert.Equal(4, report.InflectionFeatures.TopUnmappedTags.Count);
        Assert.Contains(report.InflectionFeatures.TopUnmappedTags, tag => tag.Tag == "c2" && tag.Count == 1);
        Assert.Contains(report.InflectionFeatures.TopUnmappedTags, tag => tag.Tag == "myCustom" && tag.Count == 1);
        Assert.Contains(report.InflectionFeatures.TopUnmappedTags, tag => tag.Tag == "SG" && tag.Count == 1);
        Assert.Contains(report.InflectionFeatures.TopUnmappedTags, tag => tag.Tag == "PAUC" && tag.Count == 1);
    }

    [Fact]
    public void AgreementRoleAmbiguityFlagsUncontainedPersonOrVerbNumberOnly()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ClearEntriesAndFeatures(cache);
            var en = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;

            var verb = AddPos(cache, "Verb", "Verb");
            var noun = AddPos(cache, "Noun", "Noun");

            var person = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(person);
            person.CatalogSourceId = "fPers";
            var p1 = AddFeatureValue(cache, person, "1", "first", catalogSourceId: "v1");
            // CatalogSourceId wins over GlossAbbreviation, so an explicit role gloss does not suppress ambiguity.
            var p1RoleGloss = AddFeatureValue(cache, person, "1", "first role gloss", catalogSourceId: "v1", glossAbbr: "SBJ.1SG");

            var number = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(number);
            number.CatalogSourceId = "fNum";
            var pl = AddFeatureValue(cache, number, "PL", "plural", catalogSourceId: "vPl");

            var subjType = cache.ServiceLocator.GetInstance<IFsFeatStrucTypeFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.TypesOC.Add(subjType);
            subjType.CatalogSourceId = "tSubjAgr";
            var subjAgr = cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(subjAgr);
            subjAgr.TypeRA = subjType;

            var adjAgr = cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(adjAgr);
            adjAgr.CatalogSourceId = "cAdjAgr";

            var unknownContainer = cache.ServiceLocator.GetInstance<IFsComplexFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(unknownContainer);
            unknownContainer.Name.set_String(en, "CustomAgr");

            var slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            verb.AffixSlotsOC.Add(slot);
            slot.Name.set_String(en, "Agr");
            var template = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            verb.AffixTemplatesOS.Add(template);
            template.Name.set_String(en, "VerbTemplate");
            template.PrefixSlotsRS.Add(slot);

            // 1. Ambiguous: verb prefix with uncontained fPers inside VerbTemplate.
            var ambigPerson = AddInflAffix(cache, verb, "ni-", "1SG", vern, en);
            ambigPerson.SlotsRC.Add(slot);
            SetClosedFs(cache, fs => ambigPerson.InflFeatsOA = fs, person, p1);

            // 2. Ambiguous: verb prefix with uncontained fNum.
            var ambigVerbNum = AddInflAffix(cache, verb, "wa-", "PL", vern, en);
            SetClosedFs(cache, fs => ambigVerbNum.InflFeatsOA = fs, number, pl);

            // 3. Ambiguous: person inside unrecognized complex feature container.
            var ambigContainer = AddInflAffix(cache, verb, "ku-", "1", vern, en);
            var outer = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            ambigContainer.InflFeatsOA = outer;
            var complexSpec = cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
            outer.FeatureSpecsOC.Add(complexSpec);
            complexSpec.FeatureRA = unknownContainer;
            SetClosedFs(cache, fs => complexSpec.ValueOA = fs, person, p1);

            // 4. Ambiguous: gloss-only affix with bare "3SG" and no role marker.
            AddInflAffix(cache, verb, "a-", "3SG", vern, en);

            // 5. Clear: verb prefix wrapped in tSubjAgr type container.
            var clearSubj = AddInflAffix(cache, verb, "tu-", "1", vern, en);
            var subjOuter = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            clearSubj.InflFeatsOA = subjOuter;
            var subjSpec = cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
            subjOuter.FeatureSpecsOC.Add(subjSpec);
            subjSpec.FeatureRA = subjAgr;
            SetClosedFs(cache, fs => subjSpec.ValueOA = fs, person, p1);

            // 6. Clear: concord container cAdjAgr wrapping person.
            var clearConcord = AddInflAffix(cache, noun, "m-", "1", vern, en);
            var concordOuter = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
            clearConcord.InflFeatsOA = concordOuter;
            var concordSpec = cache.ServiceLocator.GetInstance<IFsComplexValueFactory>().Create();
            concordOuter.FeatureSpecsOC.Add(concordSpec);
            concordSpec.FeatureRA = adjAgr;
            SetClosedFs(cache, fs => concordSpec.ValueOA = fs, person, p1);

            // 7. Clear: plain noun plural (fNum without person).
            var clearNounPl = AddInflAffix(cache, noun, "-s", "PL", vern, en);
            SetClosedFs(cache, fs => clearNounPl.InflFeatsOA = fs, number, pl);

            // 8. Clear: gloss-only affix with explicit SBJ role marker.
            AddInflAffix(cache, verb, "n-", "SBJ.1SG", vern, en);

            // 9. Ambiguous: CatalogSourceId (fPers/v1) wins over role GlossAbbreviation ("SBJ.1SG").
            var ambigCatalogWins = AddInflAffix(cache, verb, "si-", "SBJ.1SG", vern, en);
            SetClosedFs(cache, fs => ambigCatalogWins.InflFeatsOA = fs, person, p1RoleGloss);

            // 10. Ambiguous: slash syncretism without role markers ("1SG/3PL").
            AddInflAffix(cache, verb, "li-", "1SG/3PL", vern, en);

            // 11. Ambiguous: slash syncretism where only one branch carries a role marker ("SBJ.1SG/3SG").
            AddInflAffix(cache, verb, "ta-", "SBJ.1SG/3SG", vern, en);

            // 12. Clear: slash syncretism where every branch carries a role marker ("SBJ.1SG/OBJ.3SG").
            AddInflAffix(cache, verb, "na-", "SBJ.1SG/OBJ.3SG", vern, en);
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.NotNull(report.AgreementRoleAmbiguity);
        Assert.Equal(12, report.AgreementRoleAmbiguity.CheckedInflectionalMsas);
        Assert.Equal(7, report.AgreementRoleAmbiguity.AmbiguousCount);
        Assert.Equal(1, report.AgreementRoleAmbiguity.AmbiguousTemplateCount);
        Assert.Contains(report.AgreementRoleAmbiguity.Flagged,
            gap => gap.Features.Contains("fPers") && gap.Templates.Contains("VerbTemplate"));
        Assert.Contains(report.AgreementRoleAmbiguity.Flagged,
            gap => gap.Features.Contains("fNum"));
        Assert.Contains(report.AgreementRoleAmbiguity.Flagged,
            gap => gap.Features.Contains("gloss:3SG"));
        Assert.Contains(report.AgreementRoleAmbiguity.Flagged,
            gap => gap.Label == "SBJ.1SG" && gap.Features.Contains("fPers"));
        Assert.Contains(report.AgreementRoleAmbiguity.Flagged,
            gap => gap.Features.Contains("gloss:1SG/3PL"));
        Assert.Contains(report.AgreementRoleAmbiguity.Flagged,
            gap => gap.Features.Contains("gloss:SBJ.1SG/3SG"));
        Assert.Equal(12, report.InflectionFeatures.TotalInflectionalMsas);
        // Affix 3 (unrecognized complex container) is skipped by PanGloss and therefore unmapped.
        Assert.Equal(11, report.InflectionFeatures.MappedInflectionalMsas);
        Assert.Equal(91.7, report.InflectionFeatures.InflectionalMsaCoveragePercent);
    }

    [Fact]
    public void StemPosCheckAcceptsOnlyStandardPanGlossCatalogSourceIds()
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            ClearEntriesAndFeatures(cache);
            var en = cache.DefaultAnalWs;
            var vern = cache.DefaultVernWs;

            var standardIds = new[] { "Verb", "Noun", "ProperNoun", "Adjective", "Adverb", "Numeral" };
            foreach (var id in standardIds)
            {
                var pos = AddPos(cache, id, id);
                AddStem(cache, "w" + id, id.ToLowerInvariant(), null, pos, en, vern);
            }
            var nonStandard = AddPos(cache, "Particle", "CustomNonStandardPos");
            AddStem(cache, "pa", "particle", null, nonStandard, en, vern);
        });

        var report = TranslationReadinessSweep.Run(cache);

        Assert.Equal(7, report.Stems.Total);
        Assert.Equal(0, report.Stems.MissingEnglishGlossOrDefinition);
        Assert.Equal(1, report.Stems.MissingStandardPosCatalogSourceId);
        Assert.Equal(100.0, report.Stems.EnglishGlossCoveragePercent);
        Assert.Equal(85.7, report.Stems.PosCatalogSourceIdCoveragePercent);
    }

    private static void ClearEntriesAndFeatures(LcmCache cache)
    {
        foreach (var entry in cache.LangProject.LexDbOA.Entries.ToArray())
            entry.Delete();
        if (cache.LangProject.MsFeatureSystemOA is { } ms)
        {
            foreach (var feature in ms.FeaturesOC.ToArray())
                feature.Delete();
            foreach (var type in ms.TypesOC.ToArray())
                type.Delete();
        }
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
        LcmCache cache, IFsClosedFeature feature, string abbr, string name, string? catalogSourceId,
        string? glossAbbr = null)
    {
        var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
        feature.ValuesOC.Add(value);
        value.Abbreviation.set_String(cache.DefaultAnalWs, abbr);
        value.Name.set_String(cache.DefaultAnalWs, name);
        if (glossAbbr is not null) value.GlossAbbreviation.set_String(cache.DefaultAnalWs, glossAbbr);
        if (catalogSourceId is not null) value.CatalogSourceId = catalogSourceId;
        return value;
    }

    private static IMoInflAffMsa AddInflAffix(
        LcmCache cache, IPartOfSpeech pos, string form, string gloss, int vernWs, int enWs)
    {
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
        var affixForm = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
        entry.LexemeFormOA = affixForm;
        affixForm.Form.set_String(vernWs, form);
        var msa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        msa.PartOfSpeechRA = pos;
        var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.MorphoSyntaxAnalysisRA = msa;
        sense.Gloss.set_String(enWs, gloss);
        return msa;
    }

    private static void SetClosedFs(
        LcmCache cache, Action<IFsFeatStruc> attach, IFsClosedFeature feature, IFsSymFeatVal value)
    {
        var fs = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
        attach(fs);
        var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
        fs.FeatureSpecsOC.Add(spec);
        spec.FeatureRA = feature;
        spec.ValueRA = value;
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
