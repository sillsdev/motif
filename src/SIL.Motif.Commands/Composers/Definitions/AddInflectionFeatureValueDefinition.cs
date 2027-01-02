using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds one symbolic value to an existing closed inflection feature.</summary>
internal sealed class AddInflectionFeatureValueDefinition : ComposerDefinition<AddInflectionFeatureValueIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-add-inflection-feature-value";

    /// <inheritdoc />
    public override string Composer => "AddInflectionFeatureValue";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-features"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("feature", IdRole.Reference, required: true),
        Field.Text("name", required: true),
        Field.Text("abbreviation"),
        Field.Text("ws"),
        Field.Text("catalogSourceId"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_add_inflection_feature_value");

    /// <inheritdoc />
    public override AddInflectionFeatureValueIntent Parse(JsonElement authored) =>
        AddInflectionFeatureValueIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AddInflectionFeatureValueIntent intent) =>
        AddInflectionFeatureValueComposer.Build(context.Cache, intent, context.MintId);
}
