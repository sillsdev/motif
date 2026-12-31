using SIL.Motif.Model.Effects;
using DryRunResult = SIL.Motif.Model.DryRun.DryRun;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Projection;

/// <summary>Shapes a Runner <see cref="DryRunResult"/> into a <see cref="DryRunProjection"/>.</summary>
public static class DryRunProjectionBuilder
{
    public static DryRunProjection Build(string proposalId, DryRunResult dryRun, Proposal? proposal = null,
        System.Func<string, string?>? verbOf = null)
    {
        var effects = proposal is null ? EffectProjectionBuilder.Build(dryRun.ExpectedEffects) :
            EffectProjectionBuilder.Build(dryRun.ExpectedEffects, proposal, verbOf);
        var projection = new DryRunProjection(proposalId, dryRun.IntentDigest, dryRun.BaselineNote,
            effects, dryRun.EffectDigest, dryRun.Anchor.FootprintDigest)
        {
            Warnings = ExtractWarnings(effects),
            AnswersDigest = proposal is not null && AnswerOperations.Records(proposal).Count > 0 ? AnswerOperations.Digest(proposal) : null,
        };
        return proposal is null ? projection : projection with { Operations = OrderOperations(proposal) };
    }

    internal static IReadOnlyList<string> ExtractWarnings(IReadOnlyList<EffectView> effects) => effects
        .Where(effect => effect.Field == ExpectedEffect.WarningField)
        .Select(effect => effect.Preview is { ValueKind: System.Text.Json.JsonValueKind.Object } preview &&
            preview.TryGetProperty("warning", out var warning) && warning.ValueKind == System.Text.Json.JsonValueKind.String
                ? warning.GetString() : null)
        .OfType<string>()
        .Distinct(System.StringComparer.Ordinal)
        .ToArray();

    // Level by level, each level in authored order; a level is one past the deepest dependency's.
    private static IReadOnlyList<ProposalOperationView> OrderOperations(Proposal proposal)
    {
        var operations = proposal.Operations;
        // Keyed by identity, so a dependency spelled with another prefix still names its operation (ADR 0012).
        var indexOf = new Dictionary<CanonicalId, int>(operations.Count);
        for (var index = 0; index < operations.Count; index++) indexOf.Add(operations[index].OperationId, index);
        var open = new int[operations.Count];
        var dependents = new List<int>?[operations.Count];
        for (var index = 0; index < operations.Count; index++)
            foreach (var dependency in operations[index].DependsOn)
            {
                if (!indexOf.TryGetValue(dependency.OperationId, out var prior))
                    throw new System.IO.InvalidDataException("The Proposal dependency graph names an absent operation.");
                (dependents[prior] ??= new List<int>()).Add(index);
                open[index]++;
            }

        var level = new int[operations.Count];
        var ready = new Queue<int>(operations.Count);
        for (var index = 0; index < operations.Count; index++)
            if (open[index] == 0) ready.Enqueue(index);
        var reached = 0;
        while (ready.TryDequeue(out var next))
        {
            reached++;
            foreach (var dependent in dependents[next] ?? Enumerable.Empty<int>())
            {
                level[dependent] = System.Math.Max(level[dependent], level[next] + 1);
                if (--open[dependent] == 0) ready.Enqueue(dependent);
            }
        }
        if (reached < operations.Count)
            throw new System.IO.InvalidDataException("The Proposal dependency graph has a cycle.");

        // OrderBy is stable, so authored order holds inside a level.
        return Enumerable.Range(0, operations.Count).OrderBy(index => level[index]).Select(index =>
        {
            var view = ProposalOperationView.From(operations[index]);
            return view with { DependsOn = view.DependsOn.Order(System.StringComparer.Ordinal).ToArray() };
        }).ToArray();
    }
}
