using System.IO.Enumeration;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Commands;

/// <summary>
/// The one check every caller-supplied input file or folder goes through for an agent (MCP, or the CLI with
/// <c>--autonomous</c> / <c>MOTIF_AUTONOMOUS=1</c>). An agent may read only inside the project's folder, the working
/// directory, the folders <see cref="OutFileGuard"/> lets an agent write to (so exported files can be read back), and
/// any extra folders configured in <see cref="MotifSettings.AllowedReadRoots"/>. Refusal happens before any file is
/// opened, and never quotes file contents or resolved targets outside the allowed roots.
/// </summary>
public static class ReadFileGuard
{
    /// <summary>
    /// The folders an agent may read from: the project's folder (when known), the working directory, the allowed
    /// <c>--out</c> folders, and any extra folders named by <see cref="MotifSettings.AllowedReadRoots"/>.
    /// </summary>
    public static IReadOnlyList<string> AllowedRoots(string? projectPath, string? workingDirectory = null)
    {
        var cwd = EffectiveWorkingDirectory(workingDirectory);
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var projectFull = MachineScope.FullPath(projectPath, cwd);
            if (Path.GetDirectoryName(projectFull) is { Length: > 0 } projectDir)
                roots.Add(OutFileGuard.RealPath(projectDir));
        }
        roots.Add(OutFileGuard.RealPath(MachineScope.FullPath(cwd)));
        roots.AddRange(OutFileGuard.AllowedRoots(projectPath));
        foreach (var extra in ExtraReadRoots(cwd)) roots.Add(extra);
        return roots.Distinct(HostPaths.Comparer).ToList();
    }

    /// <summary>Whether <paramref name="filePath"/> resolves (after symlinks) inside the agent's allowed read roots.</summary>
    public static bool IsInsideRoots(string? projectPath, string filePath, string? workingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var cwd = EffectiveWorkingDirectory(workingDirectory);
            var real = OutFileGuard.RealPath(MachineScope.FullPath(filePath, cwd));
            var roots = AllowedRoots(projectPath, cwd);
            return Inside(real, roots);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a refusal if <paramref name="actor"/> is an agent and <paramref name="path"/> resolves outside the allowed
    /// read roots; otherwise <see langword="null"/>. Never opens <paramref name="path"/> or quotes its contents.
    /// </summary>
    public static Refusal? Check(string? path, string? projectPath, Actor actor, string? workingDirectory = null, string? argument = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent || string.IsNullOrWhiteSpace(path)) return null;
        var cwd = EffectiveWorkingDirectory(workingDirectory);
        IReadOnlyList<string> roots;
        try { roots = AllowedRoots(projectPath, cwd); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Confined(path, [], argument);
        }
        try
        {
            var real = OutFileGuard.RealPath(MachineScope.FullPath(path, cwd));
            return Inside(real, roots) ? null : Confined(path, roots, argument);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Confined(path, roots, argument);
        }
    }

    /// <summary>
    /// Checks <paramref name="path"/> like <see cref="Check"/>, and if it resolves to an existing directory, walks the
    /// directory tree checking that no symlink or reparse point (optionally matching <paramref name="searchPattern"/>
    /// for files) resolves outside the allowed read roots. Never opens any file inside the directory.
    /// </summary>
    public static Refusal? CheckDirectory(string? path, string? projectPath, Actor actor, string? workingDirectory = null,
        string? argument = null, string? searchPattern = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return CheckDirectory(path, projectPath, actor.IsAgent, workingDirectory, argument, searchPattern);
    }

    internal static Refusal? CheckDirectory(string? path, string? projectPath, bool isAgent, string? workingDirectory = null,
        string? argument = null, string? searchPattern = null)
    {
        if (!isAgent || string.IsNullOrWhiteSpace(path)) return null;
        var cwd = EffectiveWorkingDirectory(workingDirectory);
        IReadOnlyList<string> roots;
        string real;
        try
        {
            roots = AllowedRoots(projectPath, cwd);
            real = OutFileGuard.RealPath(MachineScope.FullPath(path, cwd));
            if (!Inside(real, roots)) return Confined(path, roots, argument);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Confined(path, [], argument);
        }
        if (!Directory.Exists(real)) return null;
        try
        {
            var visited = new HashSet<string>(HostPaths.Comparer) { real };
            var pending = new Stack<string>();
            pending.Push(real);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
                {
                    var isLink = entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                    var isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                    if (isLink)
                    {
                        var target = OutFileGuard.RealPath(entry.FullName);
                        if (isDir || Directory.Exists(target))
                        {
                            if (!Inside(target, roots)) return Confined(path, roots, argument);
                            if (visited.Add(target)) pending.Push(target);
                        }
                        else if (searchPattern is null || Matches(entry.Name, searchPattern))
                        {
                            if (!Inside(target, roots)) return Confined(path, roots, argument);
                        }
                    }
                    else if (isDir)
                    {
                        if (visited.Add(entry.FullName)) pending.Push(entry.FullName);
                    }
                }
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Confined(path, roots, argument);
        }
    }

    /// <summary>
    /// Checks a query state value (<c>at</c> or <c>vs</c>) when it names a caller-supplied file via <c>file:</c>,
    /// <c>approved:</c>, or <c>export:</c>. Other states (<c>baseline</c>, Proposal ids, <c>trial:</c>, <c>draft:</c>,
    /// <c>retire:</c>) return <see langword="null"/>.
    /// </summary>
    public static Refusal? CheckQueryState(string? state, string? projectPath, Actor actor, string? workingDirectory = null,
        string? argument = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent || string.IsNullOrWhiteSpace(state)) return null;
        var trimmed = state.Trim();
        foreach (var prefix in new[] { "file:", "approved:", "export:" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
                return Check(trimmed[prefix.Length..], projectPath, actor, workingDirectory, argument);
        }
        return null;
    }

    /// <summary>
    /// Checks a query <c>in</c> word-source value (<c>file:&lt;path&gt;</c> or <c>corpus:&lt;paths&gt;</c>). Other sources
    /// (<c>texts</c>, <c>examples</c>, <c>corpus</c>, <c>trial:</c>, <c>assessment:</c>) return <see langword="null"/>.
    /// </summary>
    public static Refusal? CheckWordSource(string? source, string? projectPath, Actor actor, string? workingDirectory = null,
        string? argument = "in")
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent || string.IsNullOrWhiteSpace(source)) return null;
        var trimmed = source.Trim();
        if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 5)
            return Check(trimmed[5..], projectPath, actor, workingDirectory, argument);
        if (trimmed.StartsWith("corpus:", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 7)
            return CheckCorpusPaths(trimmed[7..], projectPath, actor, workingDirectory, argument);
        return null;
    }

    /// <summary>Checks one or more comma/newline-separated corpus paths; <c>source:&lt;id&gt;</c> entries are skipped.</summary>
    public static Refusal? CheckCorpusPaths(string? corpusPath, string? projectPath, Actor actor, string? workingDirectory = null,
        string? argument = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent || string.IsNullOrWhiteSpace(corpusPath)) return null;
        var trimmed = corpusPath.Trim();
        if (trimmed.StartsWith(ResolvedCorpus.SourcePrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var cwd = EffectiveWorkingDirectory(workingDirectory);
        // Check the literal path first so names containing commas resolve whole.
        string wholeFull;
        try { wholeFull = MachineScope.FullPath(trimmed, cwd); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Check(trimmed, projectPath, actor, cwd, argument);
        }
        if (File.Exists(wholeFull) || Directory.Exists(wholeFull))
            return CheckDirectory(wholeFull, projectPath, actor, cwd, argument, searchPattern: "*.txt");
        foreach (var rawPart in trimmed.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawPart.StartsWith(ResolvedCorpus.SourcePrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (CheckDirectory(rawPart, projectPath, actor, cwd, argument, searchPattern: "*.txt") is { } refused)
                return refused;
        }
        return null;
    }

    /// <summary>
    /// Validates every document source inside a parsed corpus bundle for an agent, refusing remote URLs,
    /// <c>file:</c> URIs, non-file URI schemes, and local paths outside allowed read roots.
    /// </summary>
    public static Refusal? CheckBundleSources(CorpusBundle bundle, string? projectPath, Actor actor, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent) return null;
        const string argument = "bundle.documents[].source";
        var cwd = EffectiveWorkingDirectory(workingDirectory);
        IReadOnlyList<string> roots;
        try { roots = AllowedRoots(projectPath, cwd); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Confined("", [], argument);
        }
        foreach (var entry in bundle.Documents)
        {
            switch (entry.Source)
            {
                case DocumentSource.Url:
                    return new Refusal(
                        RefusalCodes.ReadInputOutsideAllowedRoots,
                        FailureReason.Refused,
                        $"An agent may not fetch remote URLs from {argument}.",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["argument"] = argument,
                            ["allowedRoots"] = string.Join(";", roots),
                        });
                case DocumentSource.File file:
                    if (file.Path.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
                        (Uri.TryCreate(file.Path, UriKind.Absolute, out var uri) && !uri.IsFile))
                        return new Refusal(
                            RefusalCodes.ReadInputOutsideAllowedRoots,
                            FailureReason.Refused,
                            $"An agent may read {argument} only as a local file inside allowed roots, not a URI.",
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["argument"] = argument,
                                ["allowedRoots"] = string.Join(";", roots),
                            });
                    if (Check(file.Path, projectPath, actor, cwd, argument) is { } refused)
                        return refused;
                    break;
            }
        }
        return null;
    }

    private static string EffectiveWorkingDirectory(string? workingDirectory) =>
        string.IsNullOrWhiteSpace(workingDirectory) ? MachineScope.CurrentDirectory : workingDirectory;

    private static IEnumerable<string> ExtraReadRoots(string cwd)
    {
        var raw = MotifSettings.NonBlank(MotifSettings.AllowedReadRoots);
        if (raw is null) yield break;
        foreach (var part in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string? resolved = null;
            try { resolved = OutFileGuard.RealPath(MachineScope.FullPath(part, cwd)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            { }
            if (resolved is not null) yield return resolved;
        }
    }

    private static bool Inside(string real, IReadOnlyList<string> roots) =>
        roots.Any(root => OutFileGuard.Inside(real, root, HostPaths.IgnoreCase, Path.DirectorySeparatorChar));

    private static bool Matches(string name, string pattern) =>
        FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: HostPaths.IgnoreCase);

    private static Refusal Confined(string requested, IReadOnlyList<string> roots, string? argument)
    {
        var label = string.IsNullOrWhiteSpace(argument) ? "input file" : argument;
        var fileName = SafeFileName(requested);
        var rootsText = roots.Count == 0 ? "(none)" : string.Join(", ", roots);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["file"] = fileName,
            ["allowedRoots"] = string.Join(";", roots),
        };
        if (!string.IsNullOrWhiteSpace(argument)) facts["argument"] = argument;
        return new Refusal(
            RefusalCodes.ReadInputOutsideAllowedRoots,
            FailureReason.Refused,
            $"An agent may read {label} only under the project's folder, the working directory, the allowed --out folders, or MOTIF_ALLOWED_READ_ROOTS: {rootsText}. Move the file under one of them or add its folder to MOTIF_ALLOWED_READ_ROOTS.",
            facts);
    }

    private static string SafeFileName(string path)
    {
        try { return Path.GetFileName(path); }
        catch (ArgumentException) { return ""; }
    }
}
