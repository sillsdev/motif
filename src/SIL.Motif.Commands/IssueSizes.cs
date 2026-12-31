using System.Globalization;
using SIL.LCModel;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>The running words of an issue's words, and the corpus they were counted in.</summary>
internal sealed record CountedIssueSize(long Words, string Corpus);

/// <summary>
/// Counts an issue's size from the saved occurrence counts of the project's word-list Sources, or of the default
/// Selection when the project declares none. Nothing is parsed and nothing is written.
/// </summary>
internal static class IssueSizes
{
    /// <summary>Lets a test state the project's Sources without a FieldWorks sources list.</summary>
    internal static readonly TestHook<Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>> SourcesForTests = new();

    /// <summary>The count, or why there is none. A count is never zero.</summary>
    /// <param name="fwDataPath">The project whose saved readings are counted.</param>
    /// <param name="wordSet">A review word set or saved Selection, or null.</param>
    /// <param name="words">The words to count when no word set is named.</param>
    /// <param name="open">The project when the caller has it open, so its Sources are read without loading the Baseline.</param>
    internal static (CountedIssueSize? Count, string? Why) Count(string fwDataPath, string? wordSet, IReadOnlyList<string> words,
        LcmCache? open = null)
    {
        if (string.IsNullOrWhiteSpace(wordSet) && words.Count == 0) return (null, "it names no word set and no words");
        try
        {
            var sources = SourcesForTests.Value?.Invoke(fwDataPath) ?? (open is null
                ? ProjectSources.Entries(fwDataPath)
                : CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(SourceList.Read(open)));
            IReadOnlyList<SourceListEntry> entries = sources.Succeeded ? sources.Value! : [];
            var read = ProjectStoreCommand.ReadExisting(fwDataPath,
                CommandOutcome<Found>.Success(new Found(null, "the project has no saved readings yet")),
                (database, project) => CommandOutcome<Found>.Success(CountIn(database, project, entries, wordSet?.Trim(), words)));
            return read.Succeeded ? (read.Value!.Count, read.Value.Why) : (null, read.Refusal!.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A size only orders the list, so a count that cannot be read never fails the write it came with.
            return (null, "the saved readings could not be read: " + exception.Message);
        }
    }

    private sealed record Found(CountedIssueSize? Count, string? Why);

    private static Found CountIn(MotifDatabase database, ProjectLocator project, IReadOnlyList<SourceListEntry> entries,
        string? wordSet, IReadOnlyList<string> words)
    {
        var wanted = words;
        if (!string.IsNullOrEmpty(wordSet))
        {
            var (named, problem) = WordsOfSet(database, project, wordSet);
            if (named is null) return new Found(null, problem);
            wanted = named;
        }
        var list = GrammarCoverage.ReadList(database, project, entries);
        if (list is null) return new Found(null, "the project has no readable corpus and no default Selection to count in");
        if (list.Tokens is null) return new Found(null, "the corpus gives no occurrence counts");
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (word, count) in list.Tokens)
        {
            var key = WordTypeKey.Of(word);
            counts[key] = counts.GetValueOrDefault(key) + count;
        }
        var total = wanted.Select(WordTypeKey.Of).Distinct(StringComparer.Ordinal).Sum(word => counts.GetValueOrDefault(word));
        return total > 0
            ? new Found(new CountedIssueSize(total, CorpusName(project, entries, list)), null)
            : new Found(null, "none of its words occur in the corpus");
    }

    // A Source is named by its id: a file's path belongs to the machine, not to the project.
    private static string CorpusName(ProjectLocator project, IReadOnlyList<SourceListEntry> entries, GrammarCoverage.WordList list)
    {
        if (list.Files.Count == 0) return $"Selection {list.Name}";
        var declared = ProjectSources.Resolve(null, project.FullFwDataPath, "--corpus",
            _ => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(entries));
        return "Sources " + string.Join(", ", declared.Value!.Sources);
    }

    // A review word set of the project by its id, else a saved Selection by its name.
    private static (IReadOnlyList<string>? Words, string? Problem) WordsOfSet(MotifDatabase database, ProjectLocator project, string id)
    {
        var configuration = new ProjectConfigurationReader().Read(project);
        var set = configuration.ReviewWordSets.SingleOrDefault(item => item.Id == id);
        if (set?.Manifest is not null)
            return (ReviewWordSetManifestReader.Read(set.ResolveManifestPath(ProjectConfigurationReader.PathFor(project))!, set.Role)
                .Members.Select(member => member.Word).ToArray(), null);
        var selection = new NamedSelectionRepository(database).Get(set?.Selection ?? id);
        if (selection is null)
            return (null, string.Format(CultureInfo.InvariantCulture, "'{0}' is no review word set or saved Selection of the project", id));
        var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeResolvedReadings: false,
            includeWordContext: false, includeDefaultSelection: false);
        if (!current.Succeeded || current.Value!.ProjectSummary is null) return (null, "the project has no current Baseline");
        var resolved = CurrentEvidenceQuery.ResolveSelection(current.Value.ProjectSummary, selection);
        return resolved.Succeeded ? (resolved.Value!.Selection.Words.ToArray(), null) : (null, resolved.Refusal!.Message);
    }
}
