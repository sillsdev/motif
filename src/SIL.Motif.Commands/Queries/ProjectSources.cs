using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Scripture;

namespace SIL.Motif.Commands.Queries;

/// <summary>The corpus a verb reads and which Sources it came from.</summary>
/// <param name="Path">The corpus path; several files or folders are joined with commas.</param>
/// <param name="Sources">The ids of the Sources the path came from; empty when the verb was given a path.</param>
/// <param name="Parts">Each Source read with its kind and absolute path, in Source order; empty when the verb was given a path.</param>
public sealed record ResolvedCorpus(string Path, IReadOnlyList<string> Sources, IReadOnlyList<ResolvedSource>? Parts = null)
{
    /// <summary>The prefix of a <c>--corpus</c> value that names a registered Source instead of a path.</summary>
    public const string SourcePrefix = "source:";

    /// <summary>The line that says which Sources were read; null when the path was given.</summary>
    public string? Origin => Sources.Count == 0 ? null : "Sources: " + string.Join(", ", Sources);

    /// <summary>The line the output carries when the corpus came from registered Sources.</summary>
    public string Statement => $"corpus: {Path} (from {Origin})";
}

/// <summary>One Source a verb read.</summary>
/// <param name="Id">The Source id.</param>
/// <param name="Kind">The Source kind.</param>
/// <param name="Path">The absolute path of its file or folder.</param>
public sealed record ResolvedSource(string Id, SourceKind Kind, string Path);

/// <summary>
/// The corpora a verb reads by default: the project's Sources of kind corpus or word-list, read from the current Baseline.
/// A path the verb is given always wins, <c>source:&lt;id&gt;</c> reads one Source, and a refusal names the verb that registers one.
/// </summary>
public static class ProjectSources
{
    /// <summary>
    /// The corpus to read: <paramref name="given"/> when it is a path, the Source it names after <c>source:</c>, or every
    /// Active corpus and word-list Source of the project when it is not set.
    /// </summary>
    public static CommandOutcome<ResolvedCorpus> Resolve(string? given, string? projectPath, string flag = "--corpus") =>
        Resolve(given, projectPath, flag, null);

    /// <summary>
    /// Every Active Source whose words belong in the Affected Set's universe: corpus, word-list and non-word Sources. A non-word list
    /// is read here because its words are still words the grammar will be asked about.
    /// </summary>
    internal static CommandOutcome<ResolvedCorpus> ResolveUniverse(string projectPath,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? read = null) =>
        Resolve(null, projectPath, "--corpus", read, universe: true);

    internal static CommandOutcome<ResolvedCorpus> Resolve(string? given, string? projectPath, string flag,
        Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? read, bool universe = false)
    {
        var path = given?.Trim();
        if (!string.IsNullOrEmpty(path) && !path.StartsWith(ResolvedCorpus.SourcePrefix, StringComparison.OrdinalIgnoreCase))
            return CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(path, []));
        if (string.IsNullOrWhiteSpace(projectPath))
            return NoSource($"{flag} <words.tsv|folder|source:<id>>, and --project <fwdata> so the Sources can be read");
        var entries = (read ?? Entries)(projectPath);
        if (!entries.Succeeded) return CommandOutcome<ResolvedCorpus>.Refused(entries.Refusal!);
        var located = ProjectStoreCommand.LocateProject(projectPath);
        if (!located.Succeeded) return CommandOutcome<ResolvedCorpus>.Refused(located.Refusal!);
        var readable = entries.Value!.Where(entry => Reads(entry, universe)).ToArray();
        if (!string.IsNullOrEmpty(path))
        {
            var id = path[ResolvedCorpus.SourcePrefix.Length..].Trim();
            var named = entries.Value!.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase));
            if (named is not null && LacksPath(named, universe)) return NoPath(named);
            if (named is null || !Reads(named, universe))
                return Refuse(RefusalCodes.SourceNotFound, FailureReason.NotFound,
                    $"The project has no Active corpus or word-list Source '{id}'. List the Sources with: motif source list --project <fwdata>");
            readable = [named];
        }
        else if (entries.Value!.FirstOrDefault(entry => LacksPath(entry, universe)) is { } unset)
            return NoPath(unset);
        if (readable.Length == 0)
            return NoSource($"{flag} <words.tsv|folder|source:<id>>, or register one with: motif source add <id> --kind corpus --path <folder> --project <fwdata>");
        var paths = readable.Select(entry => Absolute(located.Value!, entry.Path)).ToArray();
        for (var index = 0; index < paths.Length; index++)
        {
            if (File.Exists(paths[index]) || Directory.Exists(paths[index])) continue;
            var entry = readable[index];
            var machineLocal = System.IO.Path.IsPathRooted(entry.Path);
            return CommandOutcome<ResolvedCorpus>.Refused(new Refusal(RefusalCodes.SourceFileMissing, FailureReason.NotFound,
                $"Source '{entry.Id}' names {paths[index]}, which does not exist on this machine." +
                (machineLocal ? " Its path is absolute, so it is machine-local and is not copied with the project." : "") +
                " Restore the file there, or copy it into the project's corpora folder and register the Source again with a relative path.",
                new Dictionary<string, string>
                {
                    ["sourceId"] = entry.Id, ["path"] = paths[index], ["machineLocal"] = machineLocal ? "true" : "false",
                }));
        }
        return CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(string.Join(",", paths), [.. readable.Select(entry => entry.Id)],
            [.. readable.Select((entry, index) => new ResolvedSource(entry.Id, entry.Kind, paths[index]))]));
    }

    /// <summary>
    /// True when the project has an Active corpus or word-list Source, even one with no path, so that the read is refused.
    /// A project whose Sources cannot be read has none here.
    /// </summary>
    public static bool Declares(string projectPath) => Declares(projectPath, null);

    internal static bool Declares(string projectPath, Func<string, CommandOutcome<IReadOnlyList<SourceListEntry>>>? read, bool universe = false) =>
        (read ?? Entries)(projectPath) is { Succeeded: true } entries && entries.Value!.Any(entry => Reads(entry, universe) || LacksPath(entry, universe));

    /// <summary>A Source path as an absolute path: relative to the project's corpora folder, where corpora are kept.</summary>
    public static string Absolute(ProjectLocator project, string path) =>
        System.IO.Path.GetFullPath(path, System.IO.Path.Combine(System.IO.Path.GetDirectoryName(project.FullFwDataPath)!, "corpora"));

    private static bool Reads(SourceListEntry entry, bool universe) =>
        entry is { Status: SourceStatus.Active, Error: null } && ReadsKind(entry.Kind, universe);

    private static bool ReadsKind(SourceKind kind, bool universe) =>
        kind is SourceKind.Corpus or SourceKind.WordList || (universe && kind == SourceKind.NonWord);

    // Refused, so a read never silently covers less than the project names.
    private static bool LacksPath(SourceListEntry entry, bool universe) =>
        entry is { Status: SourceStatus.Active, Path.Length: 0 } && ReadsKind(entry.Kind, universe);

    private static CommandOutcome<ResolvedCorpus> NoPath(SourceListEntry entry) =>
        CommandOutcome<ResolvedCorpus>.Refused(new Refusal(RefusalCodes.SourcePathMissing, FailureReason.InvalidArgument,
            entry.Error!, new Dictionary<string, string> { ["sourceId"] = entry.Id }));

    private static CommandOutcome<IReadOnlyList<SourceListEntry>> Entries(string projectPath) =>
        SourceQuery.Read<IReadOnlyList<SourceListEntry>>(projectPath, null,
            (context, _, _) => CommandOutcome<IReadOnlyList<SourceListEntry>>.Success(context.Entries));

    private static CommandOutcome<ResolvedCorpus> NoSource(string how) => Refuse(RefusalCodes.CorpusNoSource, FailureReason.InvalidArgument,
        $"No corpus: pass {how}.");

    private static CommandOutcome<ResolvedCorpus> Refuse(string code, FailureReason reason, string message) =>
        CommandOutcome<ResolvedCorpus>.Refused(new Refusal(code, reason, message));
}
