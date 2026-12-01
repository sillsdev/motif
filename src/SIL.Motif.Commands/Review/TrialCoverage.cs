using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>A declared gate word set with its role and its words, in NFC and ordinal order.</summary>
/// <param name="Id">The set's id.</param>
/// <param name="Role">The declared role.</param>
/// <param name="Words">The set's words.</param>
internal sealed record ResolvedGateSet(string Id, string Role, IReadOnlyList<string> Words);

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

    /// <summary>The comparer that decides whether two spellings are one word: strict when the project keeps case.</summary>
    internal static StringComparer Comparer(bool keepCase) => keepCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>A gap naming <paramref name="required"/> words that <paramref name="measured"/> lacks, or null when none lack.</summary>
    /// <remarks><paramref name="measured"/> must use <see cref="Comparer"/> for the same <paramref name="keepCase"/>.</remarks>
    internal static ReadingCoverageGap? Gap(string set, IEnumerable<string> required, IReadOnlySet<string> measured, bool keepCase)
    {
        var missing = required.Select(word => word.Normalize(NormalizationForm.FormC)).Distinct(Comparer(keepCase))
            .Where(word => !measured.Contains(word)).Order(StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? null : new ReadingCoverageGap(set, missing.Length, [.. missing.Take(SampleSize)]);
    }

    /// <summary>
    /// The project's declared gate word sets as they stand now: a manifest set from its file, a Selection set as the
    /// Trial's own capture resolves it. Empty when the project declares no gate. The problem is set when a declared set
    /// cannot be read, which no Trial can then be held to.
    /// </summary>
    internal static (IReadOnlyList<ResolvedGateSet> Sets, string? Problem) Resolve(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            var configuration = new ProjectConfigurationReader().Read(project);
            if (configuration.GateWordSets is not { Count: > 0 } ids) return ([], null);
            var configurationPath = ProjectConfigurationReader.PathFor(project);
            var sets = new List<ResolvedGateSet>();
            CurrentEvidenceSnapshot? evidence = null;
            foreach (var id in ids.Order(StringComparer.Ordinal))
            {
                var set = configuration.ReviewWordSets.SingleOrDefault(item => item.Id == id);
                if (set is null) return ([], $"The declared gate set '{id}' is not a review word set of the project.");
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
                            includeWordContext: false, includeDefaultSelection: false);
                        if (!current.Succeeded || current.Value!.ProjectSummary is null)
                            return ([], $"The words of the declared gate set '{id}' cannot be read: the project has no current Baseline.");
                        evidence = current.Value;
                    }
                    var resolved = CurrentEvidenceQuery.ResolveSelection(evidence.ProjectSummary!, selection);
                    if (!resolved.Succeeded) return ([], $"The words of the declared gate set '{id}' cannot be read: {resolved.Refusal!.Message}");
                    words = resolved.Value!.Selection.Words;
                }
                sets.Add(new ResolvedGateSet(id, set.Role, [.. words.Select(word => word.Normalize(NormalizationForm.FormC))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]));
            }
            return (sets, null);
        }
        catch (Exception exception) when (exception is ProjectConfigurationException or IOException or UnauthorizedAccessException
            or InvalidOperationException or JsonException or InvalidDataException or FormatException)
        {
            return ([], "The project's declared gate word sets could not be read: " + exception.Message);
        }
    }

    /// <summary>The words the Trial was asked to sample as siblings, in NFC and ordinal order; empty when it sampled none.</summary>
    internal static IReadOnlyList<string> SampledSiblings(MotifDatabase database, SIL.Motif.Contract.Jobs.JobRecord job) =>
        SIL.Motif.Worker.Jobs.TrialJobInput.Parse(job.InputJson).Siblings is { } input
            ? [.. SIL.Motif.Worker.Jobs.JobWordLists.Read(database, input.Words).Select(word => word.Normalize(NormalizationForm.FormC))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]
            : [];

    /// <summary>The gaps of the resolved gate sets: the words each names that <paramref name="measured"/> lacks.</summary>
    internal static IReadOnlyList<ReadingCoverageGap> Gaps(IEnumerable<ResolvedGateSet> sets, IReadOnlySet<string> measured,
        bool keepCase) => [.. sets.Select(set => Gap(set.Id, set.Words, measured, keepCase)).OfType<ReadingCoverageGap>()];

    /// <summary>
    /// A digest of the gate a receipt vouches for: each resolved set's id, role and words, and the sampled siblings.
    /// Apply recomputes it, so a manifest, Selection or configuration edited after the receipt is refused.
    /// </summary>
    internal static string GateDigest(IEnumerable<ResolvedGateSet> sets, IEnumerable<string> siblings)
    {
        var text = new StringBuilder();
        foreach (var set in sets.OrderBy(item => item.Id, StringComparer.Ordinal))
            text.Append(set.Id).Append('\u001e').Append(set.Role).Append('\u001e').Append(string.Join('\u001f', set.Words)).Append('\n');
        text.Append("siblings\u001e").Append(string.Join('\u001f', siblings.Select(word => word.Normalize(NormalizationForm.FormC))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>The declared gate sets as a lane can recompute them: kind, count and sha256 of each, and one digest.</summary>
    internal static DeclaredWordSets DeclaredSetsOf(IEnumerable<ResolvedGateSet> sets) => DeclaredWordSets.Of(
        sets.Select(set => DeclaredWordSet.Of(set.Id, TrialGateVerdict.KindOf(set.Role) ?? set.Role, set.Words)));

    /// <summary>
    /// The declared gate sets frozen with the Trial, as its report states them. The sets are null when the Trial froze no
    /// declared gate; <c>Unreadable</c> says why the frozen inputs could not be read.
    /// </summary>
    internal static (DeclaredWordSets? Sets, string? Unreadable) FrozenDeclaredSets(MotifDatabase database,
        SIL.Motif.Contract.Jobs.JobRecord job)
    {
        try
        {
            return SIL.Motif.Worker.Jobs.TrialJobInput.Parse(job.InputJson).ReviewInputs is { } reference
                ? (SIL.Motif.Worker.Jobs.ReviewInputArtifacts.Read(database, reference).Inputs.DeclaredGate?.DeclaredSets, null)
                : (null, null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or KeyNotFoundException or
            IOException or InvalidOperationException)
        {
            return (null, exception.Message);
        }
    }

    /// <summary>The reason a Trial that left declared words unmeasured cannot be held to the expectations.</summary>
    internal static string Reason(IReadOnlyList<ReadingCoverageGap> gaps) =>
        $"The Trial's word list omits {gaps.Sum(gap => gap.Missing)} words the expectations speak for (" +
        string.Join(", ", gaps.Select(gap => $"{gap.Set} {gap.Missing}")) +
        "), so a green state would vouch for words it never measured. Name them in `uncovered` and queue a Trial that includes them.";
}
