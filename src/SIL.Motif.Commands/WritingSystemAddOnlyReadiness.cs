using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Lets a Proposal that only adds vernacular writing systems apply without a Correctness Assessment: an added writing
/// system goes at the end of the list and holds no form, and the parser reads only the first one, so no word's parse
/// can change. Making it the default is another operation, so a Proposal that does is not covered.
/// </summary>
internal static class WritingSystemAddOnlyReadiness
{
    public const string ExemptionReason =
        "The bound Dry Run shows only added vernacular writing systems, which the parser does not read until one is made the default.";

    public static string? ExemptionFor(Proposal proposal, IReadOnlyList<ExpectedEffect> effects)
    {
        if (effects.Count == 0) return null;
        return OnlyAddsWritingSystems(proposal.Operations) ? ExemptionReason : null;
    }

    /// <summary>Whether there is at least one operation and every one adds a vernacular writing system.</summary>
    public static bool OnlyAddsWritingSystems(IReadOnlyList<OperationEnvelope> operations) =>
        operations.Count > 0 && operations.All(operation =>
            operation.Kind == LangProjectVernacularWritingSystemOperationKinds.AddVernacular);
}
