using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.LCModel;

namespace SIL.Motif.Commands;

/// <summary>Takes one environment off every allomorph that holds it, and optionally deletes it.</summary>
internal sealed class DetachEnvironmentDefinition : ComposerDefinition<DetachEnvironmentIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-detach-environment";

    /// <inheritdoc />
    public override string Composer => "DetachEnvironment";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory", "conditioned-allomorphy"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("environment", IdRole.Target, required: true),
        Field.Text("expectedText", required: true),
        Field.Flag("deleteEnvironment"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_detach_environment", AgentTool: false);

    /// <inheritdoc />
    public override DetachEnvironmentIntent Parse(JsonElement authored) => DetachEnvironmentIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, DetachEnvironmentIntent intent) =>
        DetachEnvironmentComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, DetachEnvironmentIntent intent) =>
        DetachEnvironmentComposer.ReadAffectedUsers(cache, intent);
}
