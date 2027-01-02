using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

/// <summary>The typed composers in list order; after adding one or changing an Exposure, run <c>pwsh -NoProfile -Command '$env:MOTIF_UPDATE_GOLDEN=1; ./test.ps1 -Project SIL.Motif.Tests.Cli -Filter FullyQualifiedName~ComposerIndexTests'</c>.</summary>
internal static class ComposerDefinitions
{
    // One lazy instance each, so running a composer builds its own definition and no other.
    private static readonly Lazy<IComposerDefinition>[] Definitions = new Func<IComposerDefinition>[]
    {
        () => new AuthorTextDefinition(),
        () => new EditAnalysisDecisionDefinition(),
        () => new AuthorPartOfSpeechDefinition(),
        () => new AuthorInflectionClassDefinition(),
        () => new AuthorAffixSlotDefinition(),
        () => new AuthorAffixTemplateDefinition(),
        () => new EditAdhocProhibitionDefinition(),
        () => new EditInflectionalAffixDefinition(),
        () => new AuthorPhonemeDefinition(),
        () => new AuthorNaturalClassDefinition(),
        () => new EditNaturalClassDefinition(),
        () => new EditAffixSlotDefinition(),
        () => new EditAffixTemplateDefinition(),
        () => new EditAllomorphConditionDefinition(),
        () => new OrderAllomorphsDefinition(),
        () => new AuthorLexemeFormDefinition(),
        () => new AuthorFeatureStructureDefinition(),
        () => new AuthorInflectionFeatureDefinition(),
        () => new AuthorEnvironmentDefinition(),
        () => new RelinkNaturalClassDefinition(),
        () => new AuthorAlternateFormDefinition(),
        () => new AuthorLexicalEntryDefinition(),
        () => new AuthorMetathesisRuleDefinition(),
        () => new AuthorStemNameDefinition(),
        () => new AuthorPhonologicalRuleDefinition(),
        () => new AuthorAffixProcessDefinition(),
        () => new AuthorAffixProcessAllomorphDefinition(),
        () => new AuthorFeatureValueDefinition(),
        () => new AuthorAllomorphRequiredFeaturesDefinition(),
        () => new RemoveFeatureValueDefinition(),
        () => new AddInflectionFeatureValueDefinition(),
        () => new DeleteEmptySenseDefinition(),
        () => new MoveSenseToEntryDefinition(),
        () => new MoveExampleDefinition(),
        () => new AddExampleDefinition(),
        () => new AddSenseDefinition(),
        () => new ReorderSensesDefinition(),
        () => new SetSenseMsaDefinition(),
        () => new DeleteSenseDefinition(),
        () => new DeleteLexicalEntryDefinition(),
        () => new MergeLexicalEntriesDefinition(),
        () => new MergeSensesDefinition(),
        () => new RemoveAlternateFormDefinition(),
        () => new LinkVariantDefinition(),
        () => new UnlinkVariantDefinition(),
        () => new EditLexicalRelationDefinition(),
        () => new MakeVariantOfDefinition(),
        () => new MakeVariantsOfDefinition(),
        () => new StripVariantSensesDefinition(),
        () => new AuthorVariantEntryDefinition(),
        () => new AuthorVariantTypeDefinition(),
        () => new EditVariantTypeDefinition(),
        () => new AuthorAdhocProhibitionDefinition(),
        () => new AuthorCompoundRuleDefinition(),
        () => new EditAdhocProhibitionReferencesDefinition(),
        () => new DeleteAdhocProhibitionDefinition(),
        () => new DeleteAffixProcessDefinition(),
        () => new EditMorphTypeDefinition(),
        () => new EditTextNotesDefinition(),
        () => new ChangeAffixKindDefinition(),
        () => new EditCliticAttachmentDefinition(),
        () => new EditPhonemeDefinition(),
        () => new AuthorPhonologicalFeatureDefinition(),
        () => new AddPhonologicalFeatureValueDefinition(),
        () => new EditPhonemeFeaturesDefinition(),
        () => new EditNaturalClassFeaturesDefinition(),
        () => new MergePhonemeDefinition(),
        () => new RetirePhonemeDefinition(),
        () => new SplitPhonemeDefinition(),
        () => new EditAffixInflectionClassesDefinition(),
        () => new EditDerivationalAffixRestrictionDefinition(),
        () => new AuthorExceptionFeatureDefinition(),
        () => new EditExceptionFeatureDefinition(),
        () => new EditExceptionFeaturesDefinition(),
        () => new AddExceptionFeaturesDefinition(),
        () => new TagStemsByQueryDefinition(),
        () => new RemoveExceptionFeatureDefinition(),
        () => new EditPhonologicalRuleFeaturesDefinition(),
        () => new EditPhonologicalRuleDefinition(),
        () => new OrderPhonologicalRulesDefinition(),
        () => new SetPhonologicalRuleDisabledDefinition(),
        () => new DeletePhonologicalRuleDefinition(),
        () => new EditCompoundRuleDefinition(),
        () => new DeleteCompoundRuleDefinition(),
        () => new EditAffixPartOfSpeechDefinition(),
        () => new EditPartOfSpeechInflectionClassDefaultDefinition(),
        () => new EditInflectionClassDefinition(),
        () => new EditInflectionClassParentDefinition(),
        () => new EditPartOfSpeechParentDefinition(),
        () => new EditStemAllomorphStemNameDefinition(),
        () => new AuthorStemNameParadigmDefinition(),
        () => new DeleteStemNameDefinition(),
        () => new EditStemNameDefinition(),
        () => new EditStemInflectionClassDefinition(),
        () => new ReclassifyEntryDefinition(),
        () => new SetNoDefaultCompoundingDefinition(),
        () => new SetMaxRootsDefinition(),
        () => new SetDelReappsDefinition(),
        () => new SetCatalogSourceIdDefinition(),
        () => new SetTextOccurrenceAnalysisDefinition(),
        () => new SetMorphBundleSenseDefinition(),
        () => new SetActiveParserDefinition(),
        () => new SetAffixMaxAppsDefinition(),
        () => new SetNotOnCliticsDefinition(),
        () => new SetCharacterClassDefinition(),
        () => new AddVernacularWritingSystemDefinition(),
        () => new AddAnalysisWritingSystemDefinition(),
        () => new SetDefaultVernacularDefinition(),
        () => new SetHomographWsDefinition(),
        () => new TransduceFormsDefinition(),
        () => new RewriteEnvironmentsDefinition(),
        () => new AuthorCircumfixDefinition(),
        () => new AddMorphoSyntaxAnalysisDefinition(),
        () => new SetEntryDoNotParseDefinition(),
        () => new SetEntryAttributionDefinition(),
        () => new SetProjectAttributionDefinition(),
        () => new RewriteLexemeFormDefinition(),
        () => new EditAllomorphFormDefinition(),
        () => new EditCitationFormDefinition(),
        () => new EditLexicalTextDefinition("definition"),
        () => new EditLexicalTextDefinition("gloss"),
        () => new EditLexicalTextDefinition("lexical-note"),
        () => new SetStemPartOfSpeechDefinition(),
        () => new SetStemPartOfSpeechByQueryDefinition(),
        () => new RetireAllomorphDefinition(),
        () => new RetireRedundantZeroAffixDefinition(),
        () => new RetireBoundaryMarkerDefinition(),
        () => new MergeBoundaryMarkersDefinition(),
        () => new RetireAffixSlotDefinition(),
        () => new RetireAffixTemplateDefinition(),
        () => new DeleteExceptionFeatureDefinition(),
        () => new DeletePhonologicalFeatureDefinition(),
        () => new DeleteInflectionFeatureDefinition(),
        () => new DeleteInflectionFeatureValueDefinition(),
        () => new EditEnvironmentDefinition(),
        () => new DeleteEnvironmentDefinition(),
        () => new DetachEnvironmentDefinition(),
        () => new DeleteNaturalClassDefinition(),
        () => new DeleteInflectionClassDefinition(),
        () => new AuthorWordformDefinition(),
        () => new DeleteTextSegmentNoteDefinition(),
        () => new DeleteTextDefinition(),
        () => new SetTextNameDefinition(),
        () => new RecordSourceValidatedDecisionDefinition(),
        () => new AddSourceDefinition(),
        () => new SetSourceNameDefinition(),
        () => new SetSourceContextDefinition(),
        () => new SetSourceVersificationDefinition(),
        () => new SetSourceStatusDefinition(),
        () => new SetSourcePathDefinition(),
        () => new SetOccurrenceApprovalDefinition(),
    }.Select(create => new Lazy<IComposerDefinition>(create)).ToArray();

    private static readonly Lazy<IReadOnlyList<IComposerDefinition>> Every =
        new(() => Definitions.Select(definition => definition.Value).ToArray());

    /// <summary>One instance of every typed definition.</summary>
    public static IReadOnlyList<IComposerDefinition> All => Every.Value;

    internal static int LoadedCount => Definitions.Count(definition => definition.IsValueCreated);

    /// <summary>The definition for <paramref name="verb"/>, building no other when the composer index places it.</summary>
    public static IComposerDefinition? Find(string verb)
    {
        for (var index = 0; index < ComposerIndex.All.Count && index < Definitions.Length; index++)
            if (ComposerIndex.All[index].Verb == verb && Definitions[index].Value is var listed && listed.Verb == verb)
                return listed;
        // A verb the index lacks or misplaces still resolves, from every definition.
        return All.FirstOrDefault(definition => definition.Verb == verb);
    }
}

/// <summary>Builds the verb-keyed table of typed composer definitions the engine reads.</summary>
internal static class ComposerRegistry
{
    /// <summary>Builds the table; a verb declared twice throws, so two composers cannot share a command.</summary>
    public static IReadOnlyDictionary<string, IComposerDefinition> Build(IEnumerable<IComposerDefinition> typed)
    {
        var table = new Dictionary<string, IComposerDefinition>(StringComparer.Ordinal);
        foreach (var definition in typed)
            if (!table.TryAdd(definition.Verb, definition))
                throw new InvalidOperationException($"The composing verb '{definition.Verb}' is declared twice.");
        return table;
    }
}
