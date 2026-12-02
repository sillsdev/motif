using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.Config;

namespace SIL.Motif.Commands.Queries;

/// <summary>The corpus a verb reads and where its path came from.</summary>
/// <param name="Path">The corpus path; several sources are joined with commas.</param>
/// <param name="FromConfiguration">True when the path is the project's <c>[corpus] source</c> and not a path given to the verb.</param>
public sealed record ResolvedCorpus(string Path, bool FromConfiguration)
{
    /// <summary>What the key is called in refusals and in the line that says which corpus was used.</summary>
    public const string Key = "[corpus] source";

    /// <summary>The line that says which corpus was used; null when the path was given.</summary>
    public string? Origin => FromConfiguration ? Key : null;

    /// <summary>The line the output carries when the corpus came from the project configuration.</summary>
    public string Statement => $"corpus: {Path} (from {Key})";
}

/// <summary>
/// The project's declared corpus, <c>[corpus] source</c>, as the default of every verb that takes <c>--corpus</c>. A path the verb
/// is given always wins; without one the verb reads the project's declaration, and a refusal names both the flag and the key.
/// </summary>
public static class ProjectCorpusSource
{
    /// <summary>The corpus to read: <paramref name="given"/> when set, otherwise the project's <c>[corpus] source</c>.</summary>
    public static CommandOutcome<ResolvedCorpus> Resolve(string? given, string? projectPath, string flag = "--corpus")
    {
        if (!string.IsNullOrWhiteSpace(given)) return CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(given, false));
        ProjectLocator? project = null;
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var located = ProjectStoreCommand.LocateProject(projectPath);
            if (!located.Succeeded) return CommandOutcome<ResolvedCorpus>.Refused(located.Refusal!);
            project = located.Value!;
        }
        var neither = $"No corpus: pass {flag} <words.tsv|folder>, or declare one in the project's configuration with [corpus] source";
        if (project is null)
            return Refuse($"{neither} (and pass --project <fwdata> so it can be read).");
        var configPath = ProjectConfigurationReader.PathFor(project);
        ProjectConfiguration configuration;
        try { configuration = new ProjectConfigurationReader().Read(project); }
        catch (Exception exception) when (exception is ProjectConfigurationException or IOException or UnauthorizedAccessException)
        {
            return Refuse($"The configuration {Path.GetFileName(configPath)} could not be read: {exception.Message}");
        }
        if (configuration.CorpusSource is not { } source)
            return Refuse($"{neither}; {Path.GetFileName(configPath)} declares none.");
        if (Problem(project, source) is { } problem) return Refuse(problem);
        return CommandOutcome<ResolvedCorpus>.Success(new ResolvedCorpus(string.Join(",", Absolute(project, source)), true));
    }

    /// <summary>True when the project's configuration declares a corpus, or cannot be read, so that <see cref="Resolve"/> says why.</summary>
    public static bool Declares(string projectPath)
    {
        if (ProjectStoreCommand.LocateProject(projectPath) is not { Succeeded: true } located) return false;
        try { return new ProjectConfigurationReader().Read(located.Value!).CorpusSource is not null; }
        catch (Exception exception) when (exception is ProjectConfigurationException or IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>The declared source as absolute paths: a path relative to the configuration file, or several joined with commas or newlines.</summary>
    public static IReadOnlyList<string> Absolute(ProjectLocator project, string source)
    {
        var directory = Path.GetDirectoryName(ProjectConfigurationReader.PathFor(project))!;
        var whole = Path.GetFullPath(source, directory);
        return File.Exists(whole) || Directory.Exists(whole)
            ? [whole]
            : [.. CorpusWordList.SplitSources(source).Select(part => Path.GetFullPath(part, directory))];
    }

    /// <summary>Why the declared source cannot be read, naming the key and the path; null when every path exists.</summary>
    public static string? Problem(ProjectLocator project, string source)
    {
        var missing = Absolute(project, source).FirstOrDefault(path => !File.Exists(path) && !Directory.Exists(path));
        return missing is null ? null : $"[corpus] source = \"{source}\" names {missing}, which does not exist.";
    }

    private static CommandOutcome<ResolvedCorpus> Refuse(string message) => CommandOutcome<ResolvedCorpus>.Refused(
        new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument, message));
}
