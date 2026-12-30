using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds a category-owned inflectional affix slot and any initial affix assignments.</summary>
internal sealed class AuthorAffixSlotDefinition : ComposerDefinition<AuthorAffixSlotIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-author-affix-slot";

    /// <inheritdoc />
    public override string Composer => "AuthorAffixSlot";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["affix-slots-and-templates"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("category", required: true),
        Field.Text("name", required: true),
        Field.Text("ws", required: true),
        Field.Flag("optional", required: true),
        Field.Ids("assignments"),
        Field.Id("copyAssignmentsFrom"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft,
            ToolText: new(50, count => $"Draft now has {count} changes. Run motif_dry_run and a bounded motif_trial, revise, then Finalize; nothing touches the live project until Apply."));

    /// <inheritdoc />
    public override AuthorAffixSlotIntent Parse(JsonElement authored) =>
        AuthorAffixSlotIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AuthorAffixSlotIntent intent) =>
        AuthorAffixSlotComposer.Build(context.Cache, intent, context.MintId);
}
