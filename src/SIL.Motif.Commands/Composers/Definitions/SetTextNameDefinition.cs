using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets a Text's title and/or abbreviation in a named writing system while keeping its contents and analyses intact.</summary>
internal sealed class SetTextNameDefinition : ComposerDefinition<SetTextNameIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-text-name";

    /// <inheritdoc />
    public override string Composer => "SetTextName";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["texts-and-analyses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("text", IdRole.Target, required: true),
        Field.Text("ws", required: true),
        Field.Text("title"),
        Field.Text("abbreviation"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_text_name");

    /// <inheritdoc />
    public override ReplacementRule? Replaces { get; } = ReplacementRule.SameIdentity(
        SetTextNameComposer.ReplacementKey,
        "An earlier intent in this batch already sets the name of the same Text in the same writing system; author one edit.");

    /// <inheritdoc />
    public override SetTextNameIntent Parse(JsonElement authored) => SetTextNameComposer.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetTextNameIntent intent) =>
        SetTextNameComposer.Build(context.Cache, intent);
}
