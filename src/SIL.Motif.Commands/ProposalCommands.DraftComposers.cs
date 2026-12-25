using SIL.Motif.Host.LcmUtils;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Retirement;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Projection.Retirement;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// One composer a Draft is authored through, named by the CLI verb that runs it alone. The single verb and
/// <c>compose-batch</c> both run it from this description, so a batch has no path a single call lacks.
/// </summary>
/// <param name="Verb">The CLI verb, and the <c>verb</c> a batch entry names.</param>
/// <param name="Composer">The composer name recorded in the Draft's composer provenance.</param>
/// <param name="Subjects">
/// The Subjects this composer serves, each an id in <see cref="ComposerSubjects"/>, so an agent can find it by topic.
/// </param>
/// <param name="Build">Resolves the authored intent against the project to the operations it lowers to.</param>
/// <param name="ValidateAppend">
/// Checks the additions against the operations already staged: the Draft's own, then those added earlier in the
/// same batch.
/// </param>
/// <param name="ReplacePrevious">
/// Whether an operation already in the Draft is an earlier edit this intent replaces in place.
/// </param>
/// <param name="RelatedObjects">Existing objects the change affects, reported for review.</param>
/// <param name="BuildReplacing">
/// Lowers a replacement edit against the retained state after <paramref name="Build"/> verified expectations
/// against the full Draft.
/// </param>
internal sealed record DraftComposer(
    string Verb,
    string Composer,
    IReadOnlyList<string> Subjects,
    Func<LcmCache, JsonElement, CanonicalId, IReadOnlyList<OperationEnvelope>> Build,
    Action<IReadOnlyList<OperationEnvelope>, JsonElement, IReadOnlyList<OperationEnvelope>>? ValidateAppend = null,
    Func<JsonElement, OperationEnvelope, bool>? ReplacePrevious = null,
    Func<LcmCache, JsonElement, IReadOnlyList<ComposedRelatedObject>>? RelatedObjects = null,
    Func<LcmCache, JsonElement, CanonicalId, IReadOnlyList<OperationEnvelope>>? BuildReplacing = null);

public static partial class ProposalCommands
{
    /// <summary>Every composer a Draft can be authored through by intent, keyed by its CLI verb.</summary>
    internal static IReadOnlyDictionary<string, IComposerDefinition> DraftComposers { get; } =
        ComposerRegistry.Build(ComposerDefinitions.All, LegacyComposers());

    /// <summary>Every verb a Draft can be composed through, whether declared as a typed definition or not.</summary>
    public static IReadOnlyList<string> ComposerVerbs { get; } = DraftComposers.Keys.ToArray();

    /// <summary>What front ends need to offer each typed composer definition, in definition order.</summary>
    public static IReadOnlyList<ComposerDescriptor> ComposerDescriptors { get; } =
        ComposerDefinitions.All.Select(definition => new ComposerDescriptor(definition)).ToArray();

    private static DraftComposer[] LegacyComposers() => new DraftComposer[]
    {
        new("compose-author-lexeme-form", "AuthorLexemeForm", ["lexical-entries-and-glosses"], (cache, input, _) =>
            AuthorLexemeFormComposer.Build(cache, AuthorLexemeFormIntentParser.Parse(input))),
        new("compose-author-feature-structure", "AuthorFeatureStructure", ["inflection-features"], (cache, input, _) =>
            AuthorFeatureStructureComposer.Build(cache, AuthorFeatureStructureIntentParser.Parse(input))),
        new("compose-author-phoneme", "AuthorPhoneme", ["sound-inventory"], (cache, input, _) =>
            AuthorPhonemeComposer.Build(cache, AuthorPhonemeIntentParser.Parse(input))),
        new("compose-author-natural-class", "AuthorNaturalClass", ["natural-classes"], (cache, input, _) =>
            AuthorNaturalClassComposer.Build(cache, AuthorNaturalClassIntentParser.Parse(input))),
        new("compose-edit-natural-class", "EditNaturalClass", ["natural-classes"], (cache, input, _) =>
                EditNaturalClassComposer.Build(cache, EditNaturalClassIntentParser.Parse(input)),
            ReplacePrevious: (input, operation) => ReplacesTarget(input, operation,
                PhNCSegmentsSegmentsOperationKinds.AddRefSegments, PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments),
            RelatedObjects: (cache, input) =>
            {
                var intent = EditNaturalClassIntentParser.Parse(input);
                return EditNaturalClassComposer.ReadAffectedUsers(cache, intent.Target)
                    .Concat(EditNaturalClassComposer.ReadCodelessMemberWarnings(cache, intent)).ToArray();
            },
            BuildReplacing: (cache, input, _) =>
                EditNaturalClassComposer.Build(cache, EditNaturalClassIntentParser.Parse(input), checkExpected: false)),
        new("compose-relink-natural-class", "RelinkNaturalClass", ["natural-classes", "phonological-rules"], (cache, input, _) =>
                RelinkNaturalClassComposer.Build(cache, RelinkNaturalClassIntentParser.Parse(input)),
            ValidateAppend: (staged, input, operations) => RelinkNaturalClassComposer.RequireEarlierCreation(
                staged, RelinkNaturalClassIntentParser.Parse(input), operations),
            RelatedObjects: (cache, input) => EditNaturalClassComposer.ReadAffectedUsers(cache,
                RelinkNaturalClassIntentParser.Parse(input).Source)),
        new("compose-author-environment", "AuthorEnvironment", ["phonological-rules", "conditioned-allomorphy"], (cache, input, _) =>
            AuthorEnvironmentComposer.Build(cache, AuthorEnvironmentIntentParser.Parse(input))),
        new("compose-author-phonological-rule", "AuthorPhonologicalRule", ["phonological-rules"], (cache, input, _) =>
                AuthorPhonologicalRuleComposer.Build(cache, AuthorPhonologicalRuleIntentParser.Parse(input)),
            RelatedObjects: (cache, input) =>
            {
                var intent = AuthorPhonologicalRuleIntentParser.Parse(input);
                return MultiMemberOutputWarning.Read(cache, intent.Outcomes.SelectMany(outcome => outcome.Output))
                    .Concat(AlphaRuleComposeWarning.Read(cache, intent)).ToArray();
            }),
        new("compose-author-metathesis-rule", "AuthorMetathesisRule", ["phonological-rules"], (cache, input, _) =>
            AuthorMetathesisRuleComposer.Build(cache, AuthorMetathesisRuleIntentParser.Parse(input))),
        new("compose-author-part-of-speech", "AuthorPartOfSpeech", ["lexical-entries-and-glosses", "inflection-classes", "affix-slots-and-templates"], (cache, input, _) =>
            AuthorPartOfSpeechComposer.Build(cache, AuthorPartOfSpeechIntentParser.Parse(input))),
        new("compose-author-lexical-entry", "AuthorLexicalEntry", ["lexical-entries-and-glosses", "senses-and-definitions"], (cache, input, _) =>
                AuthorLexicalEntryComposer.Build(cache, AuthorLexicalEntryIntentParser.Parse(input)),
            RelatedObjects: (cache, input) => DerivationDirection.Read(cache, AuthorLexicalEntryIntentParser.Parse(input).Msa)),
        new("compose-author-inflection-feature", "AuthorInflectionFeature", ["inflection-features"], (cache, input, _) =>
            AuthorInflectionFeatureComposer.Build(cache, AuthorInflectionFeatureIntentParser.Parse(input))),
        new("compose-author-inflection-class", "AuthorInflectionClass", ["inflection-classes", "noun-class-and-gender"], (cache, input, _) =>
            AuthorInflectionClassComposer.Build(cache, AuthorInflectionClassIntentParser.Parse(input))),
        new("compose-author-stem-name", "AuthorStemName", ["stem-alternation"], (cache, input, _) =>
            AuthorStemNameComposer.Build(cache, AuthorStemNameIntentParser.Parse(input))),
        new("compose-author-alternate-form", "AuthorAlternateForm", ["stem-alternation", "conditioned-allomorphy", "lexical-entries-and-glosses"], (cache, input, _) =>
            AuthorAlternateFormComposer.Build(cache, AuthorAlternateFormIntentParser.Parse(input))),
        new("compose-author-affix-slot", "AuthorAffixSlot", ["affix-slots-and-templates"], (cache, input, _) =>
            AuthorAffixSlotComposer.Build(cache, AuthorAffixSlotIntentParser.Parse(input))),
        new("compose-author-affix-template", "AuthorAffixTemplate", ["affix-slots-and-templates"], (cache, input, _) =>
            AuthorAffixTemplateComposer.Build(cache, AuthorAffixTemplateIntentParser.Parse(input))),
        new("compose-edit-adhoc-prohibition", "EditAdhocProhibition", ["conditioned-allomorphy"], (cache, input, _) =>
                EditAdhocProhibitionComposer.Build(cache, EditAdhocProhibitionIntentParser.Parse(input)),
            ValidateAppend: (staged, _, operations) => ValidateUniqueAdhocDisabledWrites(staged, operations)),
        new("compose-edit-affix-slot", "EditAffixSlot", ["affix-slots-and-templates"], (cache, input, _) =>
                EditAffixSlotComposer.Build(cache, EditAffixSlotIntentParser.Parse(input)),
            ReplacePrevious: (input, operation) => ReplacesTarget(input, operation,
                MoInflAffixSlotOptionalOperationKinds.SetOptional, MoInflAffixSlotOptionalOperationKinds.ClearOptional,
                MoInflAffixSlotNameOperationKinds.SetName, MoInflAffixSlotNameOperationKinds.ClearName),
            RelatedObjects: (cache, input) => EditAffixSlotComposer.ReadAffectedUsers(cache,
                EditAffixSlotIntentParser.Parse(input)),
            BuildReplacing: (cache, input, _) =>
                EditAffixSlotComposer.Build(cache, EditAffixSlotIntentParser.Parse(input), checkExpected: false)),
        new("compose-edit-affix-template", "EditAffixTemplate", ["affix-slots-and-templates"], (cache, input, _) =>
                EditAffixTemplateComposer.Build(cache, EditAffixTemplateIntentParser.Parse(input)),
            ReplacePrevious: (input, operation) => ReplacesTarget(input, operation,
                MoInflAffixTemplatePrefixSlotsOperationKinds.AddRefPrefixSlots,
                MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots,
                MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots,
                MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots,
                MoInflAffixTemplateSuffixSlotsOperationKinds.RemoveRefSuffixSlots,
                MoInflAffixTemplateSuffixSlotsOperationKinds.MoveSuffixSlots),
            BuildReplacing: (cache, input, _) =>
                EditAffixTemplateComposer.Build(cache, EditAffixTemplateIntentParser.Parse(input), checkExpected: false)),
        new("compose-edit-inflectional-affix", "EditInflectionalAffix", ["affix-slots-and-templates"], (cache, input, _) =>
                EditInflectionalAffixComposer.Build(cache, EditInflectionalAffixIntentParser.Parse(input)),
            ReplacePrevious: (input, operation) => ReplacesTarget(input, operation,
                MoInflAffMsaSlotsOperationKinds.AddRefSlots, MoInflAffMsaSlotsOperationKinds.RemoveRefSlots),
            BuildReplacing: (cache, input, _) =>
                EditInflectionalAffixComposer.Build(cache, EditInflectionalAffixIntentParser.Parse(input), checkExpected: false)),
        new("compose-edit-allomorph-condition", "EditAllomorphCondition", ["conditioned-allomorphy"], (cache, input, _) =>
                EditAllomorphConditionComposer.Build(cache, EditAllomorphConditionIntentParser.Parse(input)),
            ReplacePrevious: (input, operation) => ReplacesTarget(input, operation,
                MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
                MoStemAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv,
                MoAffixAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
                MoAffixAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv,
                MoAffixAllomorphPositionOperationKinds.AddRefPosition,
                MoAffixAllomorphPositionOperationKinds.RemoveRefPosition,
                MoAffixAllomorphPositionOperationKinds.MovePosition),
            BuildReplacing: (cache, input, _) =>
                EditAllomorphConditionComposer.Build(cache, EditAllomorphConditionIntentParser.Parse(input), checkExpected: false)),
        new("order-allomorphs", "OrderAllomorphs", ["conditioned-allomorphy"], (cache, input, _) =>
                OrderAllomorphsComposer.Build(cache, OrderAllomorphsIntentParser.Parse(input)),
            ReplacePrevious: (input, operation) => ReplacesTarget(input, operation,
                LexEntryAlternateFormsOperationKinds.MoveAlternateForms),
            BuildReplacing: (cache, input, _) =>
                OrderAllomorphsComposer.Build(cache, OrderAllomorphsIntentParser.Parse(input), checkExpected: false)),
        new("compose-author-text", "AuthorText", ["texts-and-analyses"], (cache, input, _) =>
            AuthorTextDraftBuilder.Build(cache, AuthorTextIntentParser.Parse(input)),
            RelatedObjects: (cache, input) => AuthorTextExisting.Check(cache, AuthorTextIntentParser.Parse(input)) is { } held ? [held] : []),
        new("compose-edit-analysis-decision", "EditAnalysisDecision", ["texts-and-analyses"], (cache, input, _) =>
            EditAnalysisDecisionComposer.Build(cache, EditAnalysisDecisionIntentParser.Parse(input))),
    };
}
