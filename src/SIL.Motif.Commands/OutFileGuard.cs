using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;
using SIL.Motif.Worker;

namespace SIL.Motif.Commands;

/// <summary>
/// The one check every <c>--out</c> file goes through. An MCP caller may write only inside the worker root or the <c>motif-out</c>
/// folder of the system temp folder; a command-line agent (<c>--autonomous</c>) or person may write wherever the operating system permits.
/// Every agent (MCP or <c>--autonomous</c>) may replace only a file Motif wrote and that is unchanged, and no caller replaces a directory.
/// </summary>
public static class OutFileGuard
{
    private const string LedgerFile = ".motif-out-receipts.json";

    /// <summary>Writes <paramref name="whole"/> as JSON to <paramref name="path"/> and receipts it; a refusal when the path is unusable, confined or exists without <paramref name="force"/>.</summary>
    public static (OutReceipt? Receipt, Refusal? Refusal) WriteJson<T>(string path, bool force, T whole, int rows, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (path is "true" or "") return (null, Unwritable("--out needs a file path."));
        try
        {
            var bytes = ReadFile.JsonBytes(whole);
            if (WriteFile(path, bytes, force, project, actor) is { } refusal) return (null, refusal);
            var full = MachineScope.FullPath(path);
            return (new OutReceipt(full, "json", rows, Digest(bytes)), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, Unwritable(path, exception));
        }
    }

    /// <summary>
    /// Writes <paramref name="header"/> as a JSON object with <paramref name="rows"/> under <paramref name="rowsName"/>, one row
    /// at a time so a long list is never held as text, and receipts the file.
    /// </summary>
    public static (OutReceipt? Receipt, Refusal? Refusal) WriteJsonRows(string path, bool force, JsonObject header,
        string rowsName, IEnumerable<JsonNode> rows, int count, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(rows);
        if (path is "true" or "") return (null, Unwritable("--out needs a file path."));
        try
        {
            var digest = "";
            var refusal = WriteWith(path, force, project, actor, temporary =>
            {
                using (var stream = File.Create(temporary))
                {
                    using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" });
                    writer.WriteStartObject();
                    foreach (var (name, value) in header)
                    {
                        writer.WritePropertyName(name);
                        if (value is null) writer.WriteNullValue();
                        else value.WriteTo(writer);
                    }
                    writer.WriteStartArray(rowsName);
                    foreach (var row in rows)
                    {
                        row.WriteTo(writer);
                        if (writer.BytesPending > 64 * 1024) writer.Flush();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    writer.Flush();
                    stream.Write("\n"u8);
                }
                using var written = File.OpenRead(temporary);
                digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(written));
            });
            return refusal is not null ? (null, refusal)
                : (new OutReceipt(MachineScope.FullPath(path), "json", count, digest), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, Unwritable(path, exception));
        }
    }

    /// <summary>Writes <paramref name="text"/> as UTF-8 markdown to <paramref name="path"/> and receipts it, or returns the refusal.</summary>
    public static (OutReceipt? Receipt, Refusal? Refusal) WriteText(string path, bool force, string text, int rows, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (path is "true" or "") return (null, Unwritable("--out needs a file path."));
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            if (WriteFile(path, bytes, force, project, actor) is { } refusal) return (null, refusal);
            return (new OutReceipt(MachineScope.FullPath(path), "md", rows, Digest(bytes)), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, Unwritable(path, exception));
        }
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> beside the target and moves them into place, after the guard. An agent's temporary file is resolved again
    /// before the move, so a folder swapped for a link after the first check is caught; the move replaces a link at the target, never follows it.
    /// </summary>
    public static Refusal? WriteFile(string path, byte[] bytes, bool force, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return WriteWith(path, force, project, actor, temporary => File.WriteAllBytes(temporary, bytes));
    }

    /// <summary>Lets <paramref name="fill"/> write the content to a temporary file beside the target, then commits it through the one write path.</summary>
    public static Refusal? WriteWith(string path, bool force, string? project, Actor actor, Action<string> fill)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var (full, temporary, refusal) = Begin(path, force, project, actor);
        if (refusal is not null) return refusal;
        try { fill(temporary); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Abandon(temporary);
            return Unwritable(path, exception);
        }
        catch { Abandon(temporary); throw; }
        try { return Commit(full, temporary, force, project, actor); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Unwritable(path, exception);
        }
    }

    /// <summary>
    /// Starts the one write path: the guard, then a name for a temporary file beside the target (so inside the same folder, hence the same allowed
    /// root). The caller fills the temporary file and calls <see cref="Commit"/>, or <see cref="Abandon"/> when the write fails.
    /// </summary>
    public static (string Full, string Temporary, Refusal? Refusal) Begin(string path, bool force, string? project, Actor actor, bool createFolder = true)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var (full, refusal) = Prepare(path, force, project, actor);
        if (refusal is not null) return (full, "", refusal);
        if (createFolder && Path.GetDirectoryName(full) is { Length: > 0 } folder)
        {
            try { Directory.CreateDirectory(folder); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return (full, "", Unwritable(path, exception));
            }
        }
        return (full, full + "." + Guid.NewGuid().ToString("N") + ".tmp", null);
    }

    /// <summary>
    /// Ends the one write path: an agent's temporary file and target are resolved again, the ledger is written atomically before the
    /// move (a ledger that cannot be written stops the write), and the move replaces a link or hard link at the target, never writing
    /// through it.
    /// </summary>
    public static Refusal? Commit(string full, string temporary, bool force, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        try
        {
            if (actor.IsAgent)
            {
                if (IsConfined(actor))
                {
                    var roots = AllowedRoots(project);
                    if (!Inside(RealPath(temporary), roots)) return Confined(full, RealPath(full), roots);
                }
                if (Prepare(full, force, project, actor).Refusal is { } again) return again;
                if (RecordLedger(full, temporary) is { } ledger) return ledger;
            }
            else if (File.Exists(full) && !force) return Exists(full);
            File.Move(temporary, full, overwrite: force);
            return null;
        }
        finally { Abandon(temporary); }
    }

    /// <summary>The ledger file that records the files <paramref name="full"/> is written beside.</summary>
    internal static string LedgerPath(string full) => Path.Combine(Path.GetDirectoryName(RealPath(full))!, LedgerFile);

    /// <summary>Removes a temporary file the write path started and did not move.</summary>
    public static void Abandon(string temporary)
    {
        try { if (temporary.Length > 0 && File.Exists(temporary)) File.Delete(temporary); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The refusal that stops an agent creating files under the folder <paramref name="path"/> names, or null; a person is never confined.</summary>
    /// <param name="path">The folder.</param>
    /// <param name="actor">The caller whose confinement rules apply.</param>
    /// <param name="motifOnly">Also refuse a folder that already holds files and none of Motif's (a store, a config or its ledger).</param>
    /// <param name="argument">Option name shown in refusal messages (defaults to <c>--out</c>).</param>
    public static Refusal? CheckDirectory(string path, Actor actor, bool motifOnly = false, string argument = "--out")
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent) return null;
        var full = MachineScope.FullPath(path);
        var real = RealPath(full);
        if (IsConfined(actor))
        {
            var roots = AllowedRoots(null);
            if (!Inside(real, roots)) return Confined(full, real, roots, argument, isDirectory: true);
        }
        if (motifOnly && Directory.Exists(real) && Directory.EnumerateFileSystemEntries(real).Any() &&
            !Directory.EnumerateFiles(real).Any(file => file.EndsWith(".motif.db", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".motif.toml", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file) == LedgerFile))
            return new Refusal(RefusalCodes.ReadOutNotMotifFile, FailureReason.Refused,
                $"'{real}' already holds files that Motif did not write, so an agent may not write into it. Name an empty folder.", Facts(("out", full)));
        return null;
    }

    /// <summary>The full path <paramref name="path"/> names, or the refusal that stops this caller writing it.</summary>
    public static (string Full, Refusal? Refusal) Prepare(string path, bool force, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var (full, refusal, _) = PrepareWithCause(path, force, project, actor);
        return (full, refusal);
    }

    /// <summary>
    /// The refusal a destination's location earns whatever the command computes, so a surface can give it before anything is read.
    /// Whether an existing file may be replaced is judged by <see cref="Prepare"/> at the write.
    /// </summary>
    /// <param name="path">The <c>--out</c> value, or null when the call names none.</param>
    /// <param name="actor">The caller whose confinement rules apply.</param>
    public static Refusal? ForbiddenOutput(string? path, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (path is null or "" or "true") return null;
        try { return Forbidden(MachineScope.FullPath(path), null, actor); }
        // A path that cannot be resolved is the command's to report.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static Refusal? Forbidden(string full, string? project, Actor actor)
    {
        if (HasStreamSyntax(full, HostPlatform.IsWindows))
            return new Refusal(RefusalCodes.ReadOutReservedName, FailureReason.InvalidArgument,
                $"--out '{full}' names an NTFS alternate data stream (a ':' after the drive), which no call may write. Choose a plain file name.", Facts(("out", full)));
        if (IsLedgerName(Path.GetFileName(full)))
            return new Refusal(RefusalCodes.ReadOutReservedName, FailureReason.InvalidArgument,
                $"--out '{full}' names Motif's own ledger file ({LedgerFile}), which no call may write. Choose another file name.", Facts(("out", full)));
        if (!IsConfined(actor)) return null;
        var roots = AllowedRoots(project);
        var real = RealPath(full);
        return Inside(real, roots) ? null : Confined(full, real, roots);
    }

    /// <summary>As <see cref="Prepare"/>, and says whether the refusal is only that the file exists without <paramref name="force"/>.</summary>
    public static (string Full, Refusal? Refusal, bool ExistsWithoutForce) PrepareWithCause(string path, bool force, string? project, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var full = MachineScope.FullPath(path);
        if (Directory.Exists(full))
            return (full, new Refusal(RefusalCodes.ReadOutIsDirectory, FailureReason.InvalidArgument,
                $"--out '{full}' is a directory. Name a file inside it.", Facts(("out", full))), false);
        if (Forbidden(full, project, actor) is { } forbidden) return (full, forbidden, false);
        if (!actor.IsAgent)
            return File.Exists(full) && !force ? (full, Exists(full), true) : (full, null, false);
        var real = RealPath(full);
        if (File.Exists(real) && !force) return (full, Exists(full), true);
        if (File.Exists(real) && !IsUnchangedMotifFile(real))
            return (full, new Refusal(RefusalCodes.ReadOutNotMotifFile, FailureReason.Refused,
                $"'{real}' exists and Motif did not write it or it has changed since, so an agent may not replace it. Choose another file.", Facts(("out", full))), false);
        return (full, null, false);
    }

    /// <summary>Whether the full path has a ':' after its root: on Windows that addresses an alternate data stream of the file before it (<c>.motif-out-receipts.json::$DATA</c> is the ledger).</summary>
    internal static bool HasStreamSyntax(string full, bool windows) =>
        windows && full[(full.Length > 1 && full[1] == ':' && char.IsAsciiLetter(full[0]) ? 2 : 0)..].Contains(':');

    /// <summary>Whether <paramref name="name"/> is the ledger's name once an alternate-stream suffix is dropped, without regard to case.</summary>
    internal static bool IsLedgerName(string name) =>
        (name.Contains(':') ? name[..name.IndexOf(':')] : name).TrimEnd('.', ' ').Equals(LedgerFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>The folders an MCP caller may write to: the worker root and the <c>motif-out</c> folder of the system temp folder.</summary>
    public static IReadOnlyList<string> AllowedRoots(string? project)
    {
        var roots = new List<string> { RealPath(MachineScope.FullPath(RunnerOptions.ResolveRoot())), RealPath(Path.Combine(MachineScope.FullPath(MachineScope.TempRoot), "motif-out")) };
        return roots.Distinct(HostPaths.Comparer).ToList();
    }

    /// <summary>The refusal that stops this caller writing <paramref name="path"/>, or null.</summary>
    public static Refusal? Check(string path, bool force, string? project, Actor actor) => Prepare(path, force, project, actor).Refusal;

    /// <summary>Records the digest of the file about to move; a refusal when the ledger is unwritable.</summary>
    private static Refusal? RecordLedger(string full, string temporary)
    {
        var real = RealPath(full);
        var folder = Path.GetDirectoryName(real)!;
        var staging = Path.Combine(folder, LedgerFile + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var stream = File.OpenRead(temporary);
            var ledger = ReadLedger(folder);
            ledger[Path.GetFileName(real)] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
            File.WriteAllText(staging, JsonSerializer.Serialize(ledger));
            File.Move(staging, Path.Combine(folder, LedgerFile), overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(staging); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return new Refusal(RefusalCodes.ReadOutLedgerUnwritable, FailureReason.Refused,
                $"Motif could not record '{full}' in its ledger ({LedgerFile}): {exception.Message}. Nothing was written. Free the folder or choose another one.", Facts(("out", full)));
        }
    }

    private static bool IsUnchangedMotifFile(string real)
    {
        var ledger = ReadLedger(Path.GetDirectoryName(real)!);
        if (!ledger.TryGetValue(Path.GetFileName(real), out var recorded)) return false;
        using var stream = File.OpenRead(real);
        return string.Equals(recorded, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream)), StringComparison.Ordinal);
    }

    private static Dictionary<string, string> ReadLedger(string folder)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, LedgerFile))) ?? []; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));


    private static bool IsConfined(Actor actor) => actor.McpCaller is not null;

    private static bool Inside(string path, IReadOnlyList<string> roots) =>
        roots.Any(root => Inside(path, root, HostPaths.IgnoreCase, Path.DirectorySeparatorChar));

    private static Refusal Confined(string full, string real, IReadOnlyList<string> roots,
        string argument = "--out", bool isDirectory = false)
    {
        var kind = isDirectory ? "folder" : "file";
        return new(RefusalCodes.ReadOutOutsideAllowedRoots, FailureReason.Refused,
            $"{argument} '{full}' resolves to '{real}', outside the folders an MCP caller may write to " +
            $"(the worker root or the motif-out folder in system temp): {string.Join(", ", roots)}. " +
            $"Choose a {kind} inside one of them.",
            Facts(("out", full), ("allowedRoots", string.Join(";", roots))));
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or lies under it; case follows <paramref name="ignoreCase"/>, and either separator counts on Windows.</summary>
    public static bool Inside(string path, string root, bool ignoreCase, char separator)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string Normal(string text) => (separator == '\\' ? text.Replace('/', '\\') : text).TrimEnd(separator);
        var (p, r) = (Normal(path), Normal(root));
        return p.Equals(r, comparison) || p.StartsWith(r + separator, comparison);
    }

    /// <summary>
    /// The path with every symlink on it followed, one hop at a time, so a link target that itself passes through links is resolved too; the part
    /// that does not exist yet is kept as written. A chain longer than 40 links is left unresolved as an escape.
    /// </summary>
    internal static string RealPath(string path)
    {
        var full = MachineScope.FullPath(path);
        var (current, initialSegments) = SplitRooted(full, Path.DirectorySeparatorChar);
        var pending = new Stack<string>(initialSegments.Reverse());
        var hops = 0;
        while (pending.Count > 0)
        {
            var next = Path.Combine(current, pending.Pop());
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            string? target = null;
            try { target = info.LinkTarget; }
            catch (IOException) { }
            if (target is null) { current = next; continue; }
            if (++hops > 40) return Path.Combine(PathRoot(next, Path.DirectorySeparatorChar), "unresolved-link-chain");
            var resolved = MachineScope.FullPath(ResolveSymlinkTarget(current, target, Path.DirectorySeparatorChar));
            var (targetRoot, targetSegments) = SplitRooted(resolved, Path.DirectorySeparatorChar);
            current = targetRoot;
            for (var i = targetSegments.Length - 1; i >= 0; i--) pending.Push(targetSegments[i]);
        }
        return current;
    }

    /// <summary>
    /// Resolves <paramref name="target"/> relative to the symlink's parent folder <paramref name="current"/>. On Windows,
    /// a root-relative target (<c>\dir\file</c>) resolves against <paramref name="current"/>'s own volume or share root
    /// rather than the process working directory's drive.
    /// </summary>
    internal static string ResolveSymlinkTarget(string current, string target, char separator)
    {
        if (separator == '\\')
        {
            var normTarget = target.Replace('/', '\\');
            if (normTarget.StartsWith('\\') && !normTarget.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var root = PathRoot(current, '\\');
                return root + normTarget.TrimStart('\\');
            }
            if (PathRoot(normTarget, '\\').Length > 0) return normTarget;
            return current.TrimEnd('\\') + "\\" + normTarget;
        }
        return target.StartsWith(separator) ? target : current.TrimEnd(separator) + separator + target;
    }

    /// <summary>Splits a full path into its platform root and the directory/file segments after that root.</summary>
    internal static (string Root, string[] Segments) SplitRooted(string full, char separator)
    {
        var normalized = separator == '\\' ? full.Replace('/', '\\') : full;
        var (root, consumed) = ParseRoot(normalized, separator);
        var rest = consumed >= normalized.Length ? "" : normalized[consumed..];
        return (root, rest.Split(separator, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>The root prefix of <paramref name="full"/> for the given separator: <c>/</c> on Unix; drive, UNC, or extended-length prefix on Windows.</summary>
    internal static string PathRoot(string full, char separator) =>
        ParseRoot(separator == '\\' ? full.Replace('/', '\\') : full, separator).Root;

    private static (string Root, int Consumed) ParseRoot(string normalized, char separator)
    {
        if (separator == '/') return normalized.StartsWith('/') ? ("/", 1) : ("", 0);
        if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return ParseUncRoot(normalized, 8, @"\\?\UNC\");
        if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) && normalized.Length >= 6 &&
            char.IsAsciiLetter(normalized[4]) && normalized[5] == ':')
        {
            var consumed = normalized.Length >= 7 && normalized[6] == '\\' ? 7 : 6;
            return (normalized[..consumed], consumed);
        }
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            return ParseUncRoot(normalized, 2, @"\\");
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            var consumed = normalized.Length >= 3 && normalized[2] == '\\' ? 3 : 2;
            return (normalized[..consumed], consumed);
        }
        return normalized.StartsWith('\\') ? (@"\", 1) : ("", 0);
    }

    private static (string Root, int Consumed) ParseUncRoot(string normalized, int start, string prefix)
    {
        var index = start;
        while (index < normalized.Length && normalized[index] == '\\') index++;
        var serverStart = index;
        while (index < normalized.Length && normalized[index] != '\\') index++;
        var server = normalized[serverStart..index];
        if (server.Length == 0) return (prefix, Math.Min(normalized.Length, start));
        while (index < normalized.Length && normalized[index] == '\\') index++;
        var shareStart = index;
        while (index < normalized.Length && normalized[index] != '\\') index++;
        var share = normalized[shareStart..index];
        if (share.Length == 0) return (prefix, Math.Min(normalized.Length, start));
        while (index < normalized.Length && normalized[index] == '\\') index++;
        return ($@"{prefix}{server}\{share}\", index);
    }

    private static Refusal Exists(string full) => new(RefusalCodes.ReadOutExists, FailureReason.InvalidArgument,
        $"--out '{full}' exists. Pass --force to replace it, or name another file.", Facts(("out", full)));

    private static Refusal Unwritable(string path, Exception exception) =>
        exception is UnauthorizedAccessException
            ? Unwritable($"--out '{path}' could not be written because the operating system refused write access: {exception.Message} Choose a folder you can write to.")
            : Unwritable($"--out '{path}' could not be written: {exception.Message}");

    private static Refusal Unwritable(string message) =>
        new(RefusalCodes.ReadOutUnwritable, FailureReason.InvalidArgument, message);

    private static Dictionary<string, string> Facts(params (string Name, string Value)[] facts) => facts.ToDictionary(f => f.Name, f => f.Value);
}
