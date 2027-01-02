using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Builds Disabled and/or Adjacency writes for a flat ad hoc prohibition without changing the cache.</summary>
public static class EditAdhocProhibitionComposer
{
    private const string ConstructName = "EditAdhocProhibition";
    private const string Rationale = "Authored by the EditAdhocProhibition composer.";

    /// <summary>
    /// Resolves the exact target and any expected values, then returns the requested writes. A stale
    /// expected value is refused before a Draft receives an operation.
    /// </summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditAdhocProhibitionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        var target = ReferenceFieldLowering.Resolve<ICmObject>(cache, intent.Target, ConstructName);
        if (target is not IMoAlloAdhocProhib and not IMoMorphAdhocProhib)
            throw new InvalidOperationException(
                $"'{ConstructName}': target '{intent.Target.Value}' is not an ad hoc prohibition. " +
                "Only flat allomorph and morpheme prohibitions can be edited.");

        var prohibition = (IMoAdhocProhib)target;
        var operations = new List<OperationEnvelope>();
        if (intent.Disabled is { } disabled)
        {
            if (intent.ExpectedDisabled is not { } expectedDisabled)
                throw new InvalidOperationException($"'{ConstructName}': 'expectedDisabled' is required when setting 'disabled'.");
            if (prohibition.Disabled != expectedDisabled)
                throw new InvalidOperationException(
                    $"'{ConstructName}': target '{intent.Target.Value}' has Disabled={prohibition.Disabled}; " +
                    $"the intent expected Disabled={expectedDisabled}.");
            operations.Add(new OperationEnvelope(
                operationId: CanonicalId.Mint(),
                kind: MoAdhocProhibDisabledOperationKinds.SetDisabled,
                target: intent.Target,
                after: JsonSerializer.SerializeToElement(new { value = disabled }),
                rationale: Rationale));
        }

        if (intent.Adjacency is { } adjacency)
        {
            var desiredIndex = AdhocProhibitionPayload.Adjacencies.ToList().IndexOf(adjacency);
            if (desiredIndex < 0)
                throw new InvalidOperationException(
                    $"'{ConstructName}': adjacency must be one of {string.Join(", ", AdhocProhibitionPayload.Adjacencies)}.");
            if (intent.ExpectedAdjacency is { } expectedAdjacency)
            {
                var expectedIndex = AdhocProhibitionPayload.Adjacencies.ToList().IndexOf(expectedAdjacency);
                if (expectedIndex < 0)
                    throw new InvalidOperationException(
                        $"'{ConstructName}': expectedAdjacency must be one of {string.Join(", ", AdhocProhibitionPayload.Adjacencies)}.");
                if (prohibition.Adjacency != expectedIndex)
                    throw new InvalidOperationException(
                        $"'{ConstructName}': target '{intent.Target.Value}' has Adjacency={prohibition.Adjacency}; " +
                        $"the intent expected Adjacency={expectedIndex} ({expectedAdjacency}).");
            }
            var (kind, first, rest) = prohibition switch
            {
                IMoMorphAdhocProhib morph => (AdhocProhibitionPayload.Morpheme,
                    (ICmObject?)morph.FirstMorphemeRA, morph.RestOfMorphsRS.Cast<ICmObject>().ToArray()),
                IMoAlloAdhocProhib allo => (AdhocProhibitionPayload.Allomorph,
                    (ICmObject?)allo.FirstAllomorphRA, allo.RestOfAllosRS.Cast<ICmObject>().ToArray()),
                _ => ((string?)null, (ICmObject?)null, Array.Empty<ICmObject>()),
            };
            var adjacencyRationale = kind is not null && first is not null && rest.Length > 0 &&
                AdhocProhibition.BannedOrder(adjacency, first, rest) is { } order
                ? $"{Rationale} Banned order: {order} ({adjacency})."
                : Rationale;
            operations.Add(new OperationEnvelope(
                operationId: CanonicalId.Mint(),
                kind: MoAdhocProhibAdjacencyOperationKinds.SetAdjacency,
                target: intent.Target,
                after: JsonSerializer.SerializeToElement(new { value = desiredIndex }),
                rationale: adjacencyRationale));
        }

        if (operations.Count == 0)
            throw new InvalidOperationException(
                $"'{ConstructName}': provide 'expectedDisabled'/'disabled', 'adjacency', or both.");
        return operations;
    }
}
