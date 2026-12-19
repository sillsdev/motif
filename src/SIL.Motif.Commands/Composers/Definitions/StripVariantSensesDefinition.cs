using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Turns variant entries that copy their main sense into sense-less variants of that sense.</summary>
internal sealed class StripVariantSensesDefinition : ComposerDefinition<StripVariantSensesIntent>
{
    public override string Verb => "compose-strip-variant-senses";
    public override string Composer => "StripVariantSenses";
    public override IReadOnlyList<string> Subjects { get; } = ["stem-alternation", "lexical-entries-and-glosses"];
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Nested("entries", IntentShape.Of(
            Field.Id("entry", IdRole.Target, required: true),
            Field.Id("component", IdRole.Reference)), required: true, many: true));
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_strip_variant_senses");
    public override bool ScopeDependenciesToOperation => true;
    public override IReadOnlyCollection<Guid>? ExtraDependencyReferences(LcmCache cache, OperationEnvelope operation)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        if (operation.Kind == VariantLinkOperationKinds.Set &&
            operation.Target is { } target &&
            repository.TryGetObject(target.ToGuid(), out var found) &&
            found is ILexEntryRef { Owner: ILexEntry entry })
            return [entry.Guid];

        if (operation.Kind == LexSenseRemoveOperationKinds.Remove &&
            operation.After is { } after &&
            after.TryGetProperty("entry", out var entryId) &&
            SIL.Motif.Contract.Ids.CanonicalId.TryParse(entryId.GetString(), out var variantId) &&
            repository.TryGetObject(variantId.ToGuid(), out var variantObject) &&
            variantObject is ILexEntry variant)
        {
            var refs = new List<Guid>();
            foreach (var entryRef in variant.EntryRefsOS)
            {
                if (entryRef.RefType != LexEntryRefTags.krtVariant) continue;
                refs.Add(entryRef.Guid);
                foreach (var component in entryRef.ComponentLexemesRS) refs.Add(component.Guid);
            }
            return refs.Count > 0 ? refs : null;
        }

        return null;
    }
    public override StripVariantSensesIntent Parse(JsonElement authored) => StripVariantSensesIntentParser.Parse(authored);
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, StripVariantSensesIntent intent) =>
        StripVariantSensesComposer.Build(context.Cache, intent, context.MintId);
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, StripVariantSensesIntent intent) =>
        StripVariantSensesComposer.ReadDeltas(cache, intent);
}
