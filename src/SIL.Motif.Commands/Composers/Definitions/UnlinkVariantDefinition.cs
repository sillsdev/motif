using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Removes a variant reference from an entry, or removes one component from a multi-component variant reference.</summary>
internal sealed class UnlinkVariantDefinition : ComposerDefinition<UnlinkVariantIntent>
{
    public override string Verb => "compose-unlink-variant";
    public override string Composer => "UnlinkVariant";
    public override IReadOnlyList<string> Subjects { get; } = ["lexical-entries-and-glosses"];
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Id("component", IdRole.Reference),
        Field.Ids("expectedComponents", IdRole.Reference),
        Field.Flag("allowSenseless"));
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_unlink_variant");
    public override UnlinkVariantIntent Parse(JsonElement authored) => UnlinkVariantIntentParser.Parse(authored);
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, UnlinkVariantIntent intent) =>
        UnlinkVariantComposer.Build(context.Cache, intent);
}
