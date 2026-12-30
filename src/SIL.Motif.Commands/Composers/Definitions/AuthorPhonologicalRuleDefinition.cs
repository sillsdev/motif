using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a phonological rewrite rule with one or more ordered outcomes.</summary>
internal sealed class AuthorPhonologicalRuleDefinition : ComposerDefinition<AuthorPhonologicalRuleIntent>
{
    private static readonly IntentShape Variable = IntentShape.Of(
        Field.Text("variable", required: true),
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Choice("polarity", ["+", "-"]));

    private static readonly IntentShape FeatureChange = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Id("value", IdRole.Reference, required: true));

    private static readonly IntentShape InputItem = IntentShape.Of(
        Field.Id("phoneme", IdRole.Reference),
        Field.Id("naturalClass", IdRole.Reference),
        Field.Nested("variables", Variable, many: true),
        Field.Nested("change", FeatureChange, many: true).OmitFromSchema());

    private static readonly IntentShape OutputItem = IntentShape.Of(
        Field.Id("phoneme", IdRole.Reference),
        Field.Id("naturalClass", IdRole.Reference),
        Field.Nested("variables", Variable, many: true),
        Field.Nested("change", FeatureChange, many: true));

    private static readonly IntentShape RuleContext = IntentShape.Of(
        Field.Id("phoneme", IdRole.Reference),
        Field.Id("naturalClass", IdRole.Reference),
        Field.Choice("boundary", ["word", "morpheme"]),
        Field.Id("boundaryMarker", IdRole.Reference),
        Field.Nested("variables", Variable, many: true),
        Field.Flag("optional"),
        Field.Integer("minimum", min: 0, max: 100),
        Field.Integer("maximum", min: -1, max: 100));

    private static readonly IntentShape Outcome = IntentShape.Of(
        Field.Nested("output", OutputItem, required: true, many: true).WithMaxItems(8),
        Field.Nested("left", RuleContext, many: true).WithMaxItems(8),
        Field.Nested("right", RuleContext, many: true).WithMaxItems(8),
        Field.Ids("requiredFeatures", IdRole.Reference),
        Field.Ids("excludedFeatures", IdRole.Reference),
        Field.Ids("inputCategories", IdRole.Reference));

    /// <inheritdoc />
    public override string Verb => "compose-author-phonological-rule";

    /// <inheritdoc />
    public override string Composer => "AuthorPhonologicalRule";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["phonological-rules"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Choice("direction", ["left-to-right", "right-to-left", "simultaneous"], required: true),
        Field.Nested("input", InputItem, required: true, many: true).WithMaxItems(8),
        Field.Nested("output", OutputItem, many: true).WithMaxItems(8),
        Field.Nested("rightHandSides", Outcome, many: true).WithMinItems(1),
        Field.Nested("left", RuleContext, many: true).WithMaxItems(8),
        Field.Nested("right", RuleContext, many: true).WithMaxItems(8),
        Field.Ids("inputCategories", IdRole.Reference),
        Field.Nested("placement", AuthorAlternateFormDefinition.Placement).WithoutSchemaDescription())
        .ExclusiveChoice(
            ("output", ["rightHandSides"]),
            ("rightHandSides", ["output", "left", "right", "inputCategories"]));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_phonological_rule",
            ToolText: new(40, count => $"Draft now has {count} operations. Run motif_dry_run and motif_trial, revise, then Finalize.",
                Descriptions: new Dictionary<string, string>
                    { ["input_categories"] = "Single-outcome shorthand only: part-of-speech ids (with their subcategories) the rule applies to, Black 6.1.2.2.1; FieldWorks stores required categories only. Use inputCategories inside rightHandSides for several outcomes." }));

    /// <inheritdoc />
    public override AuthorPhonologicalRuleIntent Parse(JsonElement authored) =>
        AuthorPhonologicalRuleIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorPhonologicalRuleIntent intent) =>
        AuthorPhonologicalRuleComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject> RelatedObjects(LcmCache cache, AuthorPhonologicalRuleIntent intent) =>
        MultiMemberOutputWarning.Read(cache, intent.Outcomes.SelectMany(outcome => outcome.Output))
            .Concat(AlphaRuleComposeWarning.Read(cache, intent)).ToArray();
}
