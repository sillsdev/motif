using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;

namespace SIL.Motif.Commands;

/// <summary>
/// Shared checks for Source paths: validates paths stored by <c>source add</c>, <c>compose-add-source</c> and
/// <c>compose-set-source-path</c>, formats the machine-local warning, and reports which Sources a set of operations
/// leaves Active with no path (the state in which every later Trial is refused with <c>source.path-missing</c>).
/// </summary>
internal static class SourcePathCheck
{
    /// <summary>
    /// Validates a Source path before it is stored. An empty or whitespace path returns <see langword="null"/> because
    /// clearing is allowed by <c>compose-set-source-path</c> and adding without one is handled separately.
    /// Rejects Windows paths and backslashes on non-Windows systems, relative paths that escape the project's corpora
    /// folder with <c>..</c>, and paths outside an agent's allowed read roots.
    /// </summary>
    public static Refusal? Check(string? path, string? projectPath, Actor actor,
        string? workingDirectory = null, string argument = "path", bool? isWindows = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        var windows = isWindows ?? HostPlatform.IsWindows;
        if (!windows && IsWindowsPath(trimmed))
            return InvalidPath(trimmed,
                "A Windows path cannot be used on this system. Use a path relative to the project's corpora folder with '/' separators.",
                argument);
        if (!windows && trimmed.Contains('\\', StringComparison.Ordinal))
            return InvalidPath(trimmed,
                "Backslashes are not directory separators on this system. Use '/' separators.",
                argument);

        var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? MachineScope.CurrentDirectory : workingDirectory;
        string candidate;
        if (Path.IsPathRooted(trimmed))
        {
            candidate = trimmed;
        }
        else if (!string.IsNullOrWhiteSpace(projectPath))
        {
            string corpora;
            try
            {
                var projectFull = MachineScope.FullPath(projectPath, cwd);
                var projectDir = Path.GetDirectoryName(projectFull);
                if (string.IsNullOrEmpty(projectDir))
                    return InvalidPath(trimmed, "The project folder could not be determined for this relative Source path.", argument);
                corpora = Path.GetFullPath(Path.Combine(projectDir, "corpora"));
                candidate = Path.GetFullPath(trimmed, corpora);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return InvalidPath(trimmed, "The Source path is not valid on this system.", argument);
            }
            if (EscapesCorpora(corpora, candidate, windows) || (windows && !HostPlatform.IsWindows && EscapesRelativeRoot(trimmed, true)))
                return InvalidPath(trimmed,
                    $"The relative Source path '{trimmed}' escapes the project's corpora folder. Move the file into the corpora folder or give an absolute path.",
                    argument);
        }
        else
        {
            if (EscapesRelativeRoot(trimmed, windows))
                return InvalidPath(trimmed,
                    $"The relative Source path '{trimmed}' escapes the project's corpora folder. Move the file into the corpora folder or give an absolute path.",
                    argument);
            candidate = trimmed;
        }

        return ReadFileGuard.CheckDirectory(candidate, projectPath, actor, cwd, argument: argument);
    }

    /// <summary>Whether <paramref name="path"/> is a non-empty absolute path (stored machine-locally).</summary>
    public static bool IsMachineLocal(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path.Trim());

    /// <summary>The warning text for an absolute Source path, shared by all commands that store one.</summary>
    public static string MachineLocalMessage(string path) =>
        $"The Source path {path} is absolute, so this Source is machine-local: it is not copied with the project, and every other machine needs the same path. " +
        "To make it travel with the project, copy the file into the project's corpora folder and register it with a relative path.";

    /// <summary>Whether <paramref name="operation"/> sets or creates a Source path.</summary>
    public static bool StoresPath(OperationEnvelope operation) =>
        operation.Kind is ScriptureSourceOperationKinds.Create or ScriptureSourceOperationKinds.SetPath;

    /// <summary>The trimmed <c>path</c> property of a Source create or set-path operation, or empty when absent.</summary>
    public static string PathOf(OperationEnvelope operation) => Value(operation, "path").Trim();

    /// <summary>Whether <paramref name="operation"/> can leave a Source without the path it needs.</summary>
    public static bool CanStrand(OperationEnvelope operation) => operation.Kind switch
    {
        ScriptureSourceOperationKinds.SetPath => Value(operation, "path").Length == 0,
        ScriptureSourceOperationKinds.SetStatus => Value(operation, "status") == ScriptureSourceFields.Active,
        _ => false,
    };

    /// <summary>Every Source item of every "Motif Sources" list, by the item's guid.</summary>
    public static IReadOnlyDictionary<Guid, SourceListEntry> Items(LcmCache cache) =>
        ScriptureSourceLookup.FindLists(cache).SelectMany(list => list.PossibilitiesOS)
            .Zip(SourceList.Read(cache), (item, entry) => (item.Guid, Entry: entry))
            .ToDictionary(pair => pair.Guid, pair => pair.Entry);

    /// <summary>
    /// <paramref name="before"/> with the Source operations applied in order. Applying one that is already in
    /// <paramref name="before"/> changes nothing.
    /// </summary>
    public static IReadOnlyDictionary<Guid, SourceListEntry> After(
        IReadOnlyDictionary<Guid, SourceListEntry> before, IEnumerable<OperationEnvelope> operations)
    {
        var after = new Dictionary<Guid, SourceListEntry>(before);
        foreach (var operation in operations)
        {
            if (operation.Kind == ScriptureSourceOperationKinds.Create)
            {
                if (SourceListFormat.TryParseKind(Value(operation, "kind"), out var kind))
                    after[operation.EntityId!.Value.ToGuid()] = new(Value(operation, "id"), Value(operation, "name"), kind,
                        "", "", null, null, SourceStatus.Active, Path: Value(operation, "path"));
                continue;
            }
            if (operation.Target is not { } target || !after.TryGetValue(target.ToGuid(), out var entry)) continue;
            if (operation.Kind == ScriptureSourceOperationKinds.SetPath)
                after[target.ToGuid()] = entry with { Path = Value(operation, "path") };
            else if (operation.Kind == ScriptureSourceOperationKinds.SetStatus &&
                     Enum.TryParse<SourceStatus>(Value(operation, "status"), ignoreCase: true, out var status))
                after[target.ToGuid()] = entry with { Status = status };
        }
        return after;
    }

    private static string Value(OperationEnvelope operation, string name) =>
        operation.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool IsWindowsPath(string path) =>
        (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool EscapesCorpora(string corpora, string candidate, bool windows)
    {
        var relative = Path.GetRelativePath(corpora, candidate);
        if (windows && !HostPlatform.IsWindows)
            relative = relative.Replace('\\', '/');
        return relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal)
            || Path.IsPathRooted(relative);
    }

    private static bool EscapesRelativeRoot(string relativePath, bool windows)
    {
        var normalized = windows ? relativePath.Replace('\\', '/') : relativePath;
        var depth = 0;
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..") { depth--; if (depth < 0) return true; }
            else depth++;
        }
        return false;
    }

    private static Refusal InvalidPath(string path, string message, string argument) =>
        new(RefusalCodes.SourcePathInvalid, FailureReason.InvalidArgument, message,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path, ["argument"] = argument });
}
