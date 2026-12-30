using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets or clears <c>WfiMorphBundle.SenseRA</c> on a stored <c>WfiAnalysis</c> morph.</summary>
internal sealed class SetMorphBundleSenseDefinition : ComposerDefinition<SetMorphBundleSenseIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-morph-bundle-sense";

    /// <inheritdoc />
    public override string Composer => "SetMorphBundleSense";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("analysis", IdRole.Target, required: true),
        Field.Number("index", required: true),
        Field.Id("sense", IdRole.Reference, required: true, nullable: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_morph_bundle_sense");

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameIdentity(
        SetMorphBundleSenseComposer.ReplacementKey,
        "An earlier intent in this batch already sets the same morph bundle's sense; author one edit.");

    /// <inheritdoc />
    public override SetMorphBundleSenseIntent Parse(JsonElement authored) =>
        SetMorphBundleSenseIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(
        ComposeContext context, SetMorphBundleSenseIntent intent) =>
        SetMorphBundleSenseComposer.Build(context.Cache, intent);
}
