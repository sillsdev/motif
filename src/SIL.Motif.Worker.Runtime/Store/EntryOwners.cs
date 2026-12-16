namespace SIL.Motif.Worker.Store;

/// <summary>
/// Records which project stores use each published Baseline and retained Assessment source, in
/// <c>&lt;root&gt;/entry-owners/&lt;family&gt;/&lt;key&gt;</c>, so a project that is gone or unreadable holds only its own entries.
/// </summary>
/// <remarks>
/// A record is one store path per line. An entry that already existed when its first owner was recorded may have been used by
/// projects that left no record, so that record starts with <see cref="Unattributed"/> and reads as no owner at all; an entry
/// with no record, or one that cannot be read, keeps the rule that any unreadable or missing project protects it.
/// </remarks>
public static class EntryOwners
{
    /// <summary>The first line of a record whose owners are not known to be complete.</summary>
    public const string Unattributed = "*";

    private const string Folder = "entry-owners";

    /// <summary>Records that <paramref name="storePath"/> uses the entry; <paramref name="created"/> says this call published it.</summary>
    /// <remarks>
    /// A failure to write drops the record, which leaves the entry unattributed: the safe side.
    /// </remarks>
    public static void Record(string root, string family, string key, string storePath, bool created)
    {
        var path = PathOf(root, family, key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var store = Path.GetFullPath(storePath);
            if (!File.Exists(path))
            {
                File.AppendAllText(path, (created ? "" : Unattributed + "\n") + store + "\n");
                return;
            }
            if (Read(root, family, key) is { } owners && !owners.Contains(store, SIL.Motif.Host.Platform.HostPaths.Comparer))
                File.AppendAllText(path, store + "\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Remove(root, family, key);
        }
    }

    /// <summary>The store paths that use the entry, or null when its owners are not completely known.</summary>
    public static IReadOnlyList<string>? Read(string root, string family, string key)
    {
        var path = PathOf(root, family, key);
        try
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            var lines = File.ReadAllLines(path).Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
            return lines.Length == 0 || lines.Contains(Unattributed, StringComparer.Ordinal) ? null : lines;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The keys of the family's entries that have a record naming <paramref name="storePath"/>.</summary>
    public static IReadOnlyList<string> KeysOwnedBy(string root, string family, string storePath)
    {
        var directory = Path.GetDirectoryName(PathOf(root, family, "x"))!;
        if (!Directory.Exists(directory)) return [];
        var store = Path.GetFullPath(storePath);
        var found = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var key = Path.GetFileName(file);
                if (Read(root, family, key) is { } owners && owners.Contains(store, SIL.Motif.Host.Platform.HostPaths.Comparer))
                    found.Add(key);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>Removes the record of an entry that has been deleted.</summary>
    public static void Remove(string root, string family, string key)
    {
        try { File.Delete(PathOf(root, family, key)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string PathOf(string root, string family, string key) =>
        Path.Combine(Path.GetFullPath(root), Folder, family, key);
}
