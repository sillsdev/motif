using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Retires an inflectional affix template; its slots stay.</summary>
internal sealed class RetireAffixTemplateDefinition : ComposerDefinition<RetireAffixTemplateIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-retire-affix-template";

    /// <inheritdoc />
    public override string Composer => "RetireAffixTemplate";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("template", IdRole.Target, required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_retire_affix_template", AgentTool: false);

    /// <inheritdoc />
    public override RetireAffixTemplateIntent Parse(JsonElement authored) => RetireAffixTemplateIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, RetireAffixTemplateIntent intent) =>
        RetireAffixTemplateComposer.Build(context.Cache, intent);
}
