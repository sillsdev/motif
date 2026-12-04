using SIL.LCModel;
using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Removes a phoneme that no environment, natural class, rule or affix process uses, or first stages its removal from each.</summary>
internal sealed class RetirePhonemeDefinition : ComposerDefinition<RetirePhonemeIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-retire-phoneme";

    /// <inheritdoc />
    public override string Composer => "RetirePhoneme";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("phoneme", IdRole.Target, required: true),
        Field.Flag("dropReferences"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_retire_phoneme");

    /// <inheritdoc />
    public override RetirePhonemeIntent Parse(JsonElement authored) => RetirePhonemeIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, RetirePhonemeIntent intent) =>
        RetirePhonemeComposer.Build(context.Cache, intent, context.MintId);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, RetirePhonemeIntent intent) =>
        intent.DropReferences && RetirePhonemeComposer.DropChanges(cache, intent) is { Count: > 0 } changes ? changes : null;
}
