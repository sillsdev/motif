namespace SIL.Motif.Commands;

/// <summary>The composers declared as typed definitions, in the order front ends list them.</summary>
internal static class ComposerDefinitions
{
    /// <summary>One instance of every typed definition.</summary>
    public static IReadOnlyList<IComposerDefinition> All { get; } = 
    [
        new AuthorAffixProcessDefinition(),
        new AuthorAffixProcessAllomorphDefinition(),
        new AuthorFeatureValueDefinition(),
        new AuthorAllomorphRequiredFeaturesDefinition(),
        new RemoveFeatureValueDefinition(),
        new AddInflectionFeatureValueDefinition(),
        new DeleteEmptySenseDefinition(),
        new MoveSenseToEntryDefinition(),
        new MoveExampleDefinition(),
        new AddExampleDefinition(),
        new AddSenseDefinition(),
        new SetSenseMsaDefinition(),
        new DeleteSenseDefinition(),
        new DeleteLexicalEntryDefinition(),
        new MergeLexicalEntriesDefinition(),
        new MergeSensesDefinition(),
        new RemoveAlternateFormDefinition(),
        new LinkVariantDefinition(),
        new MakeVariantOfDefinition(),
        new MakeVariantsOfDefinition(),
        new StripVariantSensesDefinition(),
        new AuthorVariantEntryDefinition(),
        new AuthorAdhocProhibitionDefinition(),
        new AuthorCompoundRuleDefinition(),
        new EditAdhocProhibitionReferencesDefinition(),
        new DeleteAdhocProhibitionDefinition(),
        new DeleteAffixProcessDefinition(),
        new EditMorphTypeDefinition(),
        new EditTextNotesDefinition(),
        new ChangeAffixKindDefinition(),
        new EditCliticAttachmentDefinition(),
        new EditPhonemeDefinition(),
        new AuthorPhonologicalFeatureDefinition(),
        new AddPhonologicalFeatureValueDefinition(),
        new EditPhonemeFeaturesDefinition(),
        new EditNaturalClassFeaturesDefinition(),
        new MergePhonemeDefinition(),
        new RetirePhonemeDefinition(),
        new SplitPhonemeDefinition(),
        new EditAffixInflectionClassesDefinition(),
        new EditDerivationalAffixRestrictionDefinition(),
        new AuthorExceptionFeatureDefinition(),
        new EditExceptionFeaturesDefinition(),
        new AddExceptionFeaturesDefinition(),
        new TagStemsByQueryDefinition(),
        new RemoveExceptionFeatureDefinition(),
        new EditPhonologicalRuleFeaturesDefinition(),
        new EditPhonologicalRuleDefinition(),
        new OrderPhonologicalRulesDefinition(),
        new SetPhonologicalRuleDisabledDefinition(),
        new DeletePhonologicalRuleDefinition(),
        new EditCompoundRuleDefinition(),
        new DeleteCompoundRuleDefinition(),
        new EditAffixPartOfSpeechDefinition(),
        new EditPartOfSpeechInflectionClassDefaultDefinition(),
        new EditInflectionClassParentDefinition(),
        new EditPartOfSpeechParentDefinition(),
        new EditStemAllomorphStemNameDefinition(),
        new AuthorStemNameParadigmDefinition(),
        new DeleteStemNameDefinition(),
        new EditStemNameDefinition(),
        new EditStemInflectionClassDefinition(),
        new SetNoDefaultCompoundingDefinition(),
        new SetActiveParserDefinition(),
        new SetAffixMaxAppsDefinition(),
        new SetNotOnCliticsDefinition(),
        new SetCharacterClassDefinition(),
        new AddVernacularWritingSystemDefinition(),
        new SetDefaultVernacularDefinition(),
        new TransduceFormsDefinition(),
        new RewriteEnvironmentsDefinition(),
        new AuthorCircumfixDefinition(),
        new AddMorphoSyntaxAnalysisDefinition(),
        new SetEntryDoNotParseDefinition(),
        new SetEntryAttributionDefinition(),
        new SetProjectAttributionDefinition(),
        new RewriteLexemeFormDefinition(),
        new EditAllomorphFormDefinition(),
        new EditCitationFormDefinition(),
        new EditLexicalTextDefinition("definition"),
        new EditLexicalTextDefinition("gloss"),
        new EditLexicalTextDefinition("lexical-note"),
        new SetStemPartOfSpeechDefinition(),
        new SetStemPartOfSpeechByQueryDefinition(),
        new RetireAllomorphDefinition(),
        new RetireRedundantZeroAffixDefinition(),
        new RetireBoundaryMarkerDefinition(),
        new MergeBoundaryMarkersDefinition(),
        new RetireAffixSlotDefinition(),
        new DeleteExceptionFeatureDefinition(),
        new EditEnvironmentDefinition(),
        new DeleteEnvironmentDefinition(),
        new DetachEnvironmentDefinition(),
        new DeleteNaturalClassDefinition(),
        new DeleteInflectionClassDefinition(),
        new AuthorWordformDefinition(),
        new DeleteTextSegmentNoteDefinition(),
        new RecordSourceValidatedDecisionDefinition(),
        new AddSourceDefinition(),
        new SetSourceNameDefinition(),
        new SetSourceContextDefinition(),
        new SetSourceVersificationDefinition(),
        new SetSourceStatusDefinition(),
        new SetOccurrenceApprovalDefinition(),
    ];
}

/// <summary>Joins typed definitions and legacy composers into the one verb-keyed table the engine reads.</summary>
internal static class ComposerRegistry
{
    /// <summary>Builds the table; a verb declared twice throws, so two composers cannot share a command.</summary>
    public static IReadOnlyDictionary<string, IComposerDefinition> Build(
        IEnumerable<IComposerDefinition> typed, IEnumerable<DraftComposer> legacy)
    {
        var table = new Dictionary<string, IComposerDefinition>(StringComparer.Ordinal);
        foreach (var definition in typed.Concat(legacy.Select(composer => (IComposerDefinition)new LegacyComposerAdapter(composer))))
            if (!table.TryAdd(definition.Verb, definition))
                throw new InvalidOperationException($"The composing verb '{definition.Verb}' is declared twice.");
        return table;
    }
}
