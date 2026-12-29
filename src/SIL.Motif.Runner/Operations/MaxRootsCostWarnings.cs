using System.Collections.Generic;
using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>Adds a Dry Run warning when a Draft lets a word hold more than <see cref="Quiet"/> stems.</summary>
internal static class MaxRootsCostWarnings
{
    internal const int Quiet = 3;

    internal static void Append(IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        foreach (var operation in operations)
        {
            if (operation.Kind != MoMorphDataMaxRootsOperationKinds.Set || operation.Target is not { } target ||
                operation.After is not { } after) continue;
            var count = after.GetProperty("value").GetInt32();
            if (count <= Quiet) continue;
            var warning = $"maxRoots={count} lets the parser try many more splits of every word, and parse time grows " +
                          "steeply above 3. Trial a few words first, long compounds included, before a whole-corpus run.";
            effects.Add(new(target, ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new { warning })));
        }
    }
}
