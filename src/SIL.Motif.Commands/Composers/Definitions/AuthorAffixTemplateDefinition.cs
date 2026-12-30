using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds an active alternative affix template to an existing category.</summary>
internal sealed class AuthorAffixTemplateDefinition : ComposerDefinition<AuthorAffixTemplateIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-affix-template";

    /// <inheritdoc />
    public override string Composer => "AuthorAffixTemplate";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("category", required: true),
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Ids("prefixSlots", required: true),
        Field.Ids("suffixSlots", required: true),
        Field.Flag("final", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(85, count => $"Draft now has {count} operations. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override AuthorAffixTemplateIntent Parse(JsonElement authored) =>
        AuthorAffixTemplateIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorAffixTemplateIntent intent) =>
        AuthorAffixTemplateComposer.Build(context.Cache, intent, context.MintId);
}
