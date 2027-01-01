using System.Text;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>The words the configured negative review word sets hold, looked up without parsing.</summary>
internal static class DeclaredNegativeWords
{
    /// <summary>What settles a word that is both gained or added and listed as negative.</summary>
    internal const string Settle = "change the Draft, or correct the list if the word is good";

    /// <summary>One warning for each lexeme or citation form of a new entry that a negative set holds.</summary>
    internal static IReadOnlyList<string> NewHeadwordWarnings(MotifDatabase database, ProjectLocator project,
        Proposal proposal)
    {
        var entries = proposal.Operations.Where(operation => operation.Kind == LexDbEntriesOperationKinds.Create)
            .Select(operation => operation.EntityId?.Value).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var headwords = proposal.Operations
            .Where(operation => operation.Kind is LexEntryLexemeFormOperationKinds.CreateLexemeForm
                    or LexEntryCitationFormOperationKinds.SetCitationForm &&
                operation.Target is { } target && entries.Contains(target.Value) &&
                operation.After?.TryGetProperty("text", out _) == true)
            .Select(operation => operation.After!.Value.GetProperty("text").GetString() ?? "")
            .Distinct(StringComparer.Ordinal).ToArray();
        if (headwords.Length == 0) return [];
        var configuration = new ProjectConfigurationReader().Read(project);
        ProjectSummarySnapshot? summary = null;
        if (configuration.ReviewWordSets.Any(set => set.Role == "negative" && set.Manifest is null))
        {
            var evidence = CurrentEvidenceQuery.ReadCurrentEvidence(database, project,
                includeResolvedReadings: false, includeWordContext: false);
            if (evidence.Succeeded) summary = evidence.Value!.ProjectSummary;
        }
        var byWord = ByWord(database, project, configuration, [], summary, summary is not null);
        var warnings = new List<string>();
        foreach (var headword in headwords)
            if (byWord.TryGetValue(headword.Trim().Normalize(NormalizationForm.FormD), out var sets))
                warnings.Add($"New headword '{headword.Normalize(NormalizationForm.FormC)}' is in negative word set " +
                    $"{string.Join(", ", sets)}: {Settle}. Finalize does not refuse it.");
        return warnings;
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> ByWord(
        MotifDatabase database, ProjectLocator project, ProjectConfiguration configuration,
        IReadOnlyList<ReviewCaptureSet> capturedSets, ProjectSummarySnapshot? summary, bool published)
    {
        var configured = configuration.ReviewWordSets.Where(set => set.Role == "negative").ToArray();
        if (configured.Length == 0)
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var byWord = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        void Add(string word, string setId)
        {
            var key = word.Trim().Normalize(NormalizationForm.FormD);
            if (key.Length == 0) return;
            if (!byWord.TryGetValue(key, out var ids)) byWord[key] = ids = new SortedSet<string>(StringComparer.Ordinal);
            ids.Add(setId);
        }
        var alreadyRead = capturedSets.Where(set => set.Role == "negative").ToDictionary(set => set.Id, StringComparer.Ordinal);
        var configurationPath = ProjectConfigurationReader.PathFor(project);
        foreach (var set in configured)
        {
            if (alreadyRead.TryGetValue(set.Id, out var captured))
            {
                foreach (var member in captured.Members) Add(member.Word, set.Id);
                continue;
            }
            if (set.Manifest is not null)
            {
                // Skip unreadable or malformed unlisted negative manifests, matching missing Selections below.
                try
                {
                    var manifest = ReviewWordSetManifestReader.Read(set.ResolveManifestPath(configurationPath)!, set.Role);
                    foreach (var member in manifest.Members) Add(member.Word, set.Id);
                }
                catch (Exception ex) when (ex is ProjectConfigurationException or IOException or InvalidDataException
                    or UnauthorizedAccessException or InvalidOperationException)
                {
                }
                continue;
            }
            if (!published || summary is null) continue;
            var selection = new NamedSelectionRepository(database).Get(set.Selection!);
            if (selection is null) continue;
            var resolved = CurrentEvidenceQuery.ResolveSelection(summary, selection);
            if (!resolved.Succeeded) continue;
            foreach (var word in resolved.Value!.Selection.Words) Add(word, set.Id);
        }
        return byWord.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray(), StringComparer.Ordinal);
    }
}
