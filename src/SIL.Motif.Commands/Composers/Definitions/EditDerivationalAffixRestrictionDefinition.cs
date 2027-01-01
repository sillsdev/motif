using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

/// <summary>Restricts the stems a derivational affix attaches to by inflection class, exception features and stem name.</summary>
internal sealed class EditDerivationalAffixRestrictionDefinition : ComposerDefinition<EditDerivationalAffixRestrictionIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-edit-derivational-affix-restriction";

    /// <inheritdoc />
    public override string Composer => "EditDerivationalAffixRestriction";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["inflection-classes", "stem-alternation"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Id("msa", IdRole.Target, required: true),
        Field.Id("fromInflectionClass", IdRole.Reference),
        Field.Flag("clearFromInflectionClass", trueOnly: true),
        Field.Ids("fromExceptionFeatures", IdRole.Reference),
        Field.Id("toInflectionClass", IdRole.Reference),
        Field.Flag("clearToInflectionClass", trueOnly: true),
        Field.Ids("toExceptionFeatures", IdRole.Reference),
        Field.Ids("alsoMsas", IdRole.Target),
        Field.Id("fromStemName", IdRole.Reference),
        Field.Flag("clearFromStemName", trueOnly: true))
        .AtMostOne("fromInflectionClass", "clearFromInflectionClass")
        .AtMostOne("fromStemName", "clearFromStemName")
        .AtMostOne("toInflectionClass", "clearToInflectionClass");

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_edit_derivational_affix_restriction");

    /// <inheritdoc />
    public override EditDerivationalAffixRestrictionIntent Parse(JsonElement authored) =>
        EditDerivationalAffixRestrictionIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, EditDerivationalAffixRestrictionIntent intent) =>
        EditDerivationalAffixRestrictionComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(
        LcmCache cache, EditDerivationalAffixRestrictionIntent intent) =>
        ToExceptionFeaturesOverwriteWarning.ReadForEdit(cache, intent);
}
