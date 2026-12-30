using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Removes a variant reference (<c>LexEntryRef</c> with <c>RefType=0</c>) from an entry, or removes one component from
/// a multi-component variant reference.
/// </summary>
/// <param name="Target">The variant reference to unlink or remove.</param>
/// <param name="Component">
/// Optional component to remove from a multi-component variant reference, or to verify on a single-component reference
/// before deleting it. Omit to remove the entire variant reference (including empty variant references with no components).
/// </param>
/// <param name="ExpectedComponents">
/// Optional guard listing the component ids the reference must currently hold, in order (use <c>[]</c> to assert an
/// empty variant reference).
/// </param>
/// <param name="AllowSenseless">
/// Must be <c>true</c> to remove a variant reference when doing so leaves the owning entry with neither a sense nor any
/// remaining variant or complex-form link.
/// </param>
public sealed record UnlinkVariantIntent(
    CanonicalId Target,
    CanonicalId? Component = null,
    IReadOnlyList<CanonicalId>? ExpectedComponents = null,
    bool AllowSenseless = false);

/// <summary>Reads a closed unlink-variant intent.</summary>
public static class UnlinkVariantIntentParser
{
    public static UnlinkVariantIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "UnlinkVariant",
            "target", "component", "expectedComponents", "allowSenseless");
        return new(
            SoundSystemIntentParsing.Id(input, "target"),
            input.TryGetProperty("component", out _) ? SoundSystemIntentParsing.Id(input, "component") : null,
            input.TryGetProperty("expectedComponents", out _)
                ? SoundSystemIntentParsing.Ids(input, "expectedComponents", ordered: true)
                : null,
            VariantIntentFlags.Optional(input, "allowSenseless"));
    }
}

/// <summary>Stages a checked removal of a variant reference or one component of a multi-component variant reference.</summary>
public static class UnlinkVariantComposer
{
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, UnlinkVariantIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (reference, source) = VariantLinkSafety.ResolveReference(cache, intent.Target);
        if (intent.ExpectedComponents is not null)
            VariantLinkSafety.RequireExpected(reference, intent.ExpectedComponents);

        var expectedComponents = reference.ComponentLexemesRS.Select(x => CanonicalId.FromGuid(x.Guid).Value).ToArray();
        var expectedTypes = reference.VariantEntryTypesRS.Select(x => CanonicalId.FromGuid(x.Guid).Value).ToArray();

        if (intent.Component is { } componentId)
        {
            if (!reference.ComponentLexemesRS.Any(x => x.Guid == componentId.ToGuid()))
                throw VariantLinkSafety.Refuse(RefusalCodes.VariantStaleReference,
                    $"Component '{componentId.Value}' is not on variant reference '{intent.Target.Value}'; " +
                    $"actual components: [{string.Join(", ", expectedComponents)}].");

            if (reference.ComponentLexemesRS.Count > 1)
                return [new(CanonicalId.Mint(), VariantLinkOperationKinds.RemoveComponent, target: intent.Target,
                    after: JsonSerializer.SerializeToElement(new
                    {
                        component = componentId.Value,
                        expectedComponents,
                        expectedTypes,
                    }),
                    rationale: "Remove one component from a multi-component variant reference.")];
        }

        VariantLinkSafety.RequireUnlinkKeepsMeaning(source, reference, intent.AllowSenseless);
        JsonElement after = intent.AllowSenseless
            ? JsonSerializer.SerializeToElement(new { expectedComponents, expectedTypes, allowSenseless = true })
            : JsonSerializer.SerializeToElement(new { expectedComponents, expectedTypes });
        return [new(CanonicalId.Mint(), VariantLinkOperationKinds.Delete, target: intent.Target,
            after: after,
            rationale: "Remove the variant reference from its entry.")];
    }
}
