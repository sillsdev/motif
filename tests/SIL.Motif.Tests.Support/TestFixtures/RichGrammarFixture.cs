using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The identity of everything <see cref="RichGrammarFixture.Add"/> made.</summary>
public sealed record RichGrammar(Guid SuffixEntry, Guid StemEntry, Guid DerivationEntry, Guid VariantEntry, Guid Slot, Guid Template,
    Guid InflectionClass, Guid StemName, Guid Environment, Guid Verb, Guid DerivationMsa);

/// <summary>Adds an inflectional suffix, a derivation, a variant and alternate forms with stem names and environments to a saved seeded project.</summary>
public static class RichGrammarFixture
{
    public const string SuffixForm = "motifsa";
    public const string AlternateSuffixForm = "motifta";
    public const string StemForm = "motifstem";
    public const string AlternateStemForm = "motifstemx";
    public const string DerivationForm = "motifder";
    public const string VariantForm = "motifavar";
    public const string EnvironmentText = "/ _ #";

    public static RichGrammar Add(string path)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, cacheLease);
        var services = cache.ServiceLocator;
        var vern = cache.DefaultVernWs;
        var anal = cache.DefaultAnalWs;
        var types = services.GetInstance<IMoMorphTypeRepository>();
        var result = default(RichGrammar)!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var noun = services.GetInstance<IPartOfSpeechRepository>().AllInstances().Single(pos => pos.Name.get_String(anal).Text == "SeededNoun");
            var verb = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verb);
            verb.Name.set_String(anal, "SeededVerb");
            var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
            noun.InflectionClassesOC.Add(inflectionClass);
            inflectionClass.Name.set_String(anal, "SeededClass");
            inflectionClass.Abbreviation.set_String(anal, "SC");
            var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            noun.AffixSlotsOC.Add(slot);
            slot.Name.set_String(anal, "SeededSlot");
            var template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
            noun.AffixTemplatesOS.Add(template);
            template.Name.set_String(anal, "SeededTemplate");
            template.SuffixSlotsRS.Add(slot);
            var stemName = services.GetInstance<IMoStemNameFactory>().Create();
            noun.StemNamesOC.Add(stemName);
            stemName.Name.set_String(anal, "SeededStemName");
            var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
            cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
            environment.StringRepresentation = TsStringUtils.MakeString(EnvironmentText, vern);

            var suffix = services.GetInstance<ILexEntryFactory>().Create();
            var suffixLexeme = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            suffix.LexemeFormOA = suffixLexeme;
            suffixLexeme.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            suffixLexeme.Form.set_String(vern, SuffixForm);
            suffixLexeme.PhoneEnvRC.Add(environment);
            suffixLexeme.InflectionClassesRC.Add(inflectionClass);
            var alternateSuffix = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            suffix.AlternateFormsOS.Add(alternateSuffix);
            alternateSuffix.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            alternateSuffix.Form.set_String(vern, AlternateSuffixForm);
            var inflectional = services.GetInstance<IMoInflAffMsaFactory>().Create();
            suffix.MorphoSyntaxAnalysesOC.Add(inflectional);
            inflectional.PartOfSpeechRA = noun;
            inflectional.SlotsRC.Add(slot);
            var suffixSense = services.GetInstance<ILexSenseFactory>().Create();
            suffix.SensesOS.Add(suffixSense);
            suffixSense.Gloss.set_String(anal, "seeded suffix");
            suffixSense.MorphoSyntaxAnalysisRA = inflectional;

            var stem = services.GetInstance<ILexEntryFactory>().Create();
            var stemLexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
            stem.LexemeFormOA = stemLexeme;
            stemLexeme.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphStem);
            stemLexeme.Form.set_String(vern, StemForm);
            var alternateStem = services.GetInstance<IMoStemAllomorphFactory>().Create();
            stem.AlternateFormsOS.Add(alternateStem);
            alternateStem.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphStem);
            alternateStem.Form.set_String(vern, AlternateStemForm);
            alternateStem.StemNameRA = stemName;
            alternateStem.PhoneEnvRC.Add(environment);
            var stemMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            stem.MorphoSyntaxAnalysesOC.Add(stemMsa);
            stemMsa.PartOfSpeechRA = noun;
            stemMsa.InflectionClassRA = inflectionClass;
            var stemSense = services.GetInstance<ILexSenseFactory>().Create();
            stem.SensesOS.Add(stemSense);
            stemSense.Gloss.set_String(anal, "Seeded Stém");
            stemSense.MorphoSyntaxAnalysisRA = stemMsa;

            var derivation = services.GetInstance<ILexEntryFactory>().Create();
            var derivationLexeme = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            derivation.LexemeFormOA = derivationLexeme;
            derivationLexeme.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            derivationLexeme.Form.set_String(vern, DerivationForm);
            var derivational = services.GetInstance<IMoDerivAffMsaFactory>().Create();
            derivation.MorphoSyntaxAnalysesOC.Add(derivational);
            derivational.FromPartOfSpeechRA = noun;
            derivational.ToPartOfSpeechRA = verb;
            derivational.FromInflectionClassRA = inflectionClass;
            var derivationSense = services.GetInstance<ILexSenseFactory>().Create();
            derivation.SensesOS.Add(derivationSense);
            derivationSense.Gloss.set_String(anal, "seeded derivation");
            derivationSense.MorphoSyntaxAnalysisRA = derivational;

            var variant = services.GetInstance<ILexEntryFactory>().Create();
            var variantLexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
            variant.LexemeFormOA = variantLexeme;
            variantLexeme.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphStem);
            variantLexeme.Form.set_String(vern, VariantForm);
            var reference = services.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(reference);
            reference.RefType = LexEntryRefTags.krtVariant;
            reference.ComponentLexemesRS.Add(stem);

            result = new RichGrammar(suffix.Guid, stem.Guid, derivation.Guid, variant.Guid, slot.Guid, template.Guid, inflectionClass.Guid,
                stemName.Guid, environment.Guid, verb.Guid, derivational.Guid);
        });
        loader.Save(cache);
        return result;
    }

    /// <summary>Gives the stem's analysis an MsFeatures structure and the derivation a ToMsFeatures structure; returns their guids.</summary>
    public static (Guid StemFeatures, Guid DerivationToFeatures) AddFeatureStructures(string path, RichGrammar rich)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, cacheLease);
        var services = cache.ServiceLocator;
        var result = default((Guid, Guid));
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var stemMsa = (IMoStemMsa)services.GetInstance<ILexEntryRepository>().GetObject(rich.StemEntry).MorphoSyntaxAnalysesOC.Single();
            stemMsa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            var derivational = (IMoDerivAffMsa)services.GetInstance<IMoMorphSynAnalysisRepository>().GetObject(rich.DerivationMsa);
            derivational.ToMsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            result = (stemMsa.MsFeaturesOA.Guid, derivational.ToMsFeaturesOA.Guid);
        });
        loader.Save(cache);
        return result;
    }
}
