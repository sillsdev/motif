using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets how many extra times HermitCrab allows a deletion rule to reapply (<c>HC/DelReapps</c>).</summary>
internal sealed class SetDelReappsDefinition : ComposerDefinition<SetDelReappsIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-del-reapps";

    /// <inheritdoc />
    public override string Composer => "SetDelReapps";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["phonological-rules"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Number("expectedDelReapps", nullable: true),
        Field.Number("delReapps", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_del_reapps");

    /// <inheritdoc />
    public override SetDelReappsIntent Parse(JsonElement authored) => SetDelReappsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetDelReappsIntent intent) =>
        SetDelReappsComposer.Build(context.Cache, intent);
}
