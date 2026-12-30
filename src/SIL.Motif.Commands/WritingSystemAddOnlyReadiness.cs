using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Lets a Proposal that only adds vernacular writing systems apply without a Correctness Assessment: an added writing
/// system goes after the existing ones and holds no form, and the parser reads only the first one, so no word's parse
/// can change. That holds only when an existing vernacular writing system stays first: the bound Dry Run must show
/// every added system at a position after 0, because into an empty list the add would become the default.
/// Making a system the default is another operation, so a Proposal that does is not covered.
/// </summary>
internal static class WritingSystemAddOnlyReadiness
{
    public const string ExemptionReason =
        "The bound Dry Run shows only added vernacular writing systems, which the parser does not read until one is made the default.";

    public static string? ExemptionFor(Proposal proposal, IReadOnlyList<ExpectedEffect> effects)
    {
        if (effects.Count == 0) return null;
        return OnlyAddsWritingSystems(proposal.Operations) && effects.All(LandsAfterTheFirst) ? ExemptionReason : null;
    }

    /// <summary>Whether the effect shows the added system after position 0 of the current list.</summary>
    private static bool LandsAfterTheFirst(ExpectedEffect effect) =>
        effect.After.Count > 0 && effect.After.Values.All(value =>
            value.StartsWith("current@", System.StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan("current@".Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var position) && position > 0);

    /// <summary>
    /// For the Trial gate, which has no Dry Run: whether the project already has a current vernacular writing system,
    /// so an add cannot become the first one.
    /// </summary>
    public static bool LandsAfterAnExistingVernacular(SIL.Motif.Contract.Projects.ProjectLocator project,
        SIL.LCModel.LcmCache? live = null) =>
        live is not null
            ? live.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Any()
            : ProjectReadCache.ReadSaved(project, (_, cache) =>
                cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Any());

    /// <summary>Whether there is at least one operation and every one adds a vernacular writing system.</summary>
    public static bool OnlyAddsWritingSystems(IReadOnlyList<OperationEnvelope> operations) =>
        operations.Count > 0 && operations.All(operation =>
            operation.Kind == LangProjectVernacularWritingSystemOperationKinds.AddVernacular);
}
