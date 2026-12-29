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

/// <summary>Reads the project's declared gate word sets and says what kind each role judges as.</summary>
internal static class TrialCoverage
{
    /// <summary>The comparer that decides whether two spellings are one word: strict when the project keeps case.</summary>
    internal static StringComparer Comparer(bool keepCase) => keepCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>The kind a declared role judges as, or null for a role that is no part of the gate (tokens, paradigm cells).</summary>
    internal static string? KindOf(string role) => role switch
    {
        _ when CompetingParse.IsGoldRole(role) => "gold",
        "negative" => "negative",
        _ => null,
    };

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

    /// <summary>The declared gate sets as a lane can recompute them: kind, count and sha256 of each, and one digest.</summary>
    internal static DeclaredWordSets DeclaredSetsOf(IEnumerable<ResolvedGateSet> sets) => DeclaredWordSets.Of(
        sets.Select(set => DeclaredWordSet.Of(set.Id, KindOf(set.Role) ?? set.Role, set.Words)));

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
}
