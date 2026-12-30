using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Authors a phonological metathesis rule that exchanges two switch items.</summary>
internal sealed class AuthorMetathesisRuleDefinition : ComposerDefinition<AuthorMetathesisRuleIntent>
{
    private static readonly IntentShape SwitchItem = IntentShape.Of(
        Field.Id("phoneme", IdRole.Reference),
        Field.Id("naturalClass", IdRole.Reference));

    /// <inheritdoc />
    public override string Verb => "compose-author-metathesis-rule";

    /// <inheritdoc />
    public override string Composer => "AuthorMetathesisRule";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["phonological-rules"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("name", required: true),
        Field.Choice("direction", ["left-to-right", "right-to-left", "simultaneous"], required: true),
        Field.Nested("left", AuthorEnvironmentDefinition.Context, many: true).WithMaxItems(8),
        Field.Nested("leftSwitch", SwitchItem, required: true),
        Field.Nested("middle", SwitchItem),
        Field.Choice("middleWith", ["left", "right"]),
        Field.Nested("rightSwitch", SwitchItem, required: true),
        Field.Nested("right", AuthorEnvironmentDefinition.Context, many: true).WithMaxItems(8),
        Field.Nested("placement", AuthorAlternateFormDefinition.Placement).WithoutSchemaDescription());

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_metathesis_rule",
            ToolText: new(45, count => $"Draft now has {count} operations. Run motif_dry_run and motif_trial, revise, then Finalize."));

    /// <inheritdoc />
    public override AuthorMetathesisRuleIntent Parse(JsonElement authored) =>
        AuthorMetathesisRuleIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorMetathesisRuleIntent intent) =>
        AuthorMetathesisRuleComposer.Build(context.Cache, intent);
}
