using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

/// <summary>Sets how many stems one word may hold, for compounds of three or more stems.</summary>
internal sealed class SetMaxRootsDefinition : ComposerDefinition<SetMaxRootsIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-max-roots";

    /// <inheritdoc />
    public override string Composer => "SetMaxRoots";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["compounding"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Number("expectedMaxRoots", nullable: true),
        Field.Number("maxRoots", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_max_roots");

    /// <inheritdoc />
    public override SetMaxRootsIntent Parse(JsonElement authored) => SetMaxRootsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetMaxRootsIntent intent) =>
        SetMaxRootsComposer.Build(context.Cache, intent);
}
