using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>What is said about a Text Motif wrote that has lost the Genre "Motif".</summary>
internal static class LostGenreWarnings
{
    private const int Named = 20;

    /// <summary>One warning for each such Text, or null when there is none.</summary>
    public static IReadOnlyList<string>? Of(ProjectSummarySnapshot summary)
    {
        var warnings = summary.EveryText().Where(text => text.GenreMissing)
            .OrderBy(text => text.Title, StringComparer.Ordinal).ThenBy(text => text.TextId).Take(Named)
            .Select(text => $"Motif wrote the Text \"{text.Title}\", and it has lost the Genre \"{MotifGenre.Name}\". " +
                "Motif still leaves it out of every count. To restore the Genre, put the operation " +
                $"{LangProjectTextsGenreOperationKinds.Restore} with target {CanonicalId.FromGuid(text.TextId).Value} " +
                "in a Proposal.")
            .ToArray();
        return warnings.Length == 0 ? null : warnings;
    }
}
