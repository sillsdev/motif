using System.Text;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// States which words the expectations speak for that the Trial never measured: the project's declared gate word sets,
/// the words of the manifests and the siblings the Trial was asked to add.
/// </summary>
internal static class TrialCoverage
{
    private const int SampleSize = 20;

    /// <summary>The set id a gap reports for the words of an expect-retired manifest.</summary>
    internal const string RetiredManifestSet = "expect-retired";

    /// <summary>The set id a gap reports for the words of an expect-added manifest.</summary>
    internal const string AddedManifestSet = "expect-added";

    /// <summary>The set id a gap reports for the siblings the Trial sampled.</summary>
    internal const string SiblingsSet = "siblings";

    /// <summary>A gap naming <paramref name="required"/> words that <paramref name="measured"/> lacks, or null when none lack.</summary>
    internal static ReadingCoverageGap? Gap(string set, IEnumerable<string> required, IReadOnlySet<string> measured)
    {
        var missing = required.Select(word => word.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(word => !measured.Contains(word)).Order(StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? null : new ReadingCoverageGap(set, missing.Length, [.. missing.Take(SampleSize)]);
    }

    /// <summary>
    /// The gaps of the project's declared gate word sets, read as they stand now: a manifest set from its file, a
    /// Selection set as the Trial's own capture resolves it. Empty when the project declares no gate. The problem is set
    /// when a declared set cannot be read, which no Trial can then be held to.
    /// </summary>
    internal static (IReadOnlyList<ReadingCoverageGap> Gaps, string? Problem) Declared(MotifDatabase database,
        ProjectLocator project, IReadOnlySet<string> measured)
    {
        try
        {
            var configuration = new ProjectConfigurationReader().Read(project);
            if (configuration.GateWordSets is not { Count: > 0 } ids) return ([], null);
            var configurationPath = ProjectConfigurationReader.PathFor(project);
            var gaps = new List<ReadingCoverageGap>();
            CurrentEvidenceSnapshot? evidence = null;
            foreach (var id in ids.Order(StringComparer.Ordinal))
            {
                var set = configuration.ReviewWordSets.Single(item => item.Id == id);
                IEnumerable<string> words;
                if (set.Manifest is not null)
                    words = ReviewWordSetManifestReader.Read(set.ResolveManifestPath(configurationPath)!, set.Role).Members
                        .Select(member => member.Word);
                else
                {
                    var selection = new NamedSelectionRepository(database).Get(set.Selection!);
                    if (selection is null) return ([], $"The declared gate set '{id}' names a Selection that no longer exists.");
                    if (evidence is null)
                    {
                        var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeResolvedReadings: false,
                            includeWordContext: false);
                        if (!current.Succeeded || current.Value!.ProjectSummary is null)
                            return ([], $"The words of the declared gate set '{id}' cannot be read: the project has no current Baseline.");
                        evidence = current.Value;
                    }
                    var resolved = CurrentEvidenceQuery.ResolveSelection(evidence.ProjectSummary!, selection);
                    if (!resolved.Succeeded) return ([], $"The words of the declared gate set '{id}' cannot be read: {resolved.Refusal!.Message}");
                    words = resolved.Value!.Selection.Words;
                }
                if (Gap(id, words, measured) is { } gap) gaps.Add(gap);
            }
            return (gaps, null);
        }
        catch (Exception exception) when (exception is ProjectConfigurationException or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            return ([], "The project's declared gate word sets could not be read: " + exception.Message);
        }
    }

    /// <summary>The reason a Trial that left declared words unmeasured cannot be held to the expectations.</summary>
    internal static string Reason(IReadOnlyList<ReadingCoverageGap> gaps) =>
        $"The Trial's word list omits {gaps.Sum(gap => gap.Missing)} words the expectations speak for (" +
        string.Join(", ", gaps.Select(gap => $"{gap.Set} {gap.Missing}")) +
        "), so a green state would vouch for words it never measured. Name them in `uncovered` and queue a Trial that includes them.";
}
