using SIL.Motif.Host;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// What a project still has to release because Apply or a Baseline capture found its parse lease busy: whether the
/// superseded Trial evidence rows are still to go, and which replaced Baseline folders. One small file per project in
/// the worker root; the next Assess, Trial or runner start finishes it, so nothing waits for a daily sweep.
/// </summary>
public sealed record PendingReleaseWork(bool Rows, IReadOnlyList<string> BaselineDigests)
{
    /// <summary>True when nothing is left to release.</summary>
    public bool IsEmpty => !Rows && BaselineDigests.Count == 0;
}

/// <summary>Reads and writes the per-project pending-release markers under the worker root.</summary>
public static class PendingRelease
{
    private const string FolderName = MotifDataPaths.PendingReleaseFolder;

    private static string Folder(string root) => Path.Combine(MachineScope.FullPath(root), FolderName);

    private static string FileFor(string root, string workspaceKey) => Path.Combine(Folder(root),
        string.Concat(workspaceKey.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')) + ".pending");

    /// <summary>Adds work to the project's marker, merging with what it already holds.</summary>
    public static void Mark(string root, string workspaceKey, bool rows, IReadOnlyCollection<string>? baselineDigests = null)
    {
        var existing = Read(root, workspaceKey, out _) ?? new PendingReleaseWork(false, []);
        var merged = new PendingReleaseWork(existing.Rows || rows,
            [.. existing.BaselineDigests.Concat(baselineDigests ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
        if (merged.IsEmpty) return;
        Directory.CreateDirectory(Folder(root));
        var lines = new List<string>();
        if (merged.Rows) lines.Add("rows");
        lines.AddRange(merged.BaselineDigests.Select(digest => "baseline " + digest));
        var path = FileFor(root, workspaceKey);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllLines(temporary, lines);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Drops one Baseline digest from the project's marker, deleting the marker when nothing is left.</summary>
    public static void Unmark(string root, string workspaceKey, string baselineDigest)
    {
        var existing = Read(root, workspaceKey, out _);
        if (existing is null || !existing.BaselineDigests.Contains(baselineDigest, StringComparer.Ordinal)) return;
        var left = new PendingReleaseWork(existing.Rows, [.. existing.BaselineDigests.Where(d => !string.Equals(d, baselineDigest, StringComparison.Ordinal))]);
        var path = FileFor(root, workspaceKey);
        if (left.IsEmpty)
        {
            File.Delete(path);
            return;
        }
        var lines = new List<string>();
        if (left.Rows) lines.Add("rows");
        lines.AddRange(left.BaselineDigests.Select(digest => "baseline " + digest));
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllLines(temporary, lines);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The work marked for the project, or null when none; <paramref name="stamp"/> says when it was last written.</summary>
    public static PendingReleaseWork? Read(string root, string workspaceKey, out DateTime stamp)
    {
        stamp = default;
        var path = FileFor(root, workspaceKey);
        try
        {
            if (!File.Exists(path)) return null;
            stamp = File.GetLastWriteTimeUtc(path);
            var rows = false;
            var digests = new List<string>();
            foreach (var line in File.ReadAllLines(path))
            {
                if (line == "rows") rows = true;
                else if (line.StartsWith("baseline ", StringComparison.Ordinal) && line.Length == "baseline ".Length + 64)
                    digests.Add(line["baseline ".Length..]);
            }
            return new PendingReleaseWork(rows, digests);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the marker unless it was written again since <paramref name="observed"/>, so work marked while a
    /// release ran is kept for the next one.
    /// </summary>
    public static void ClearIfUnchanged(string root, string workspaceKey, DateTime observed)
    {
        var path = FileFor(root, workspaceKey);
        try
        {
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) == observed) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
