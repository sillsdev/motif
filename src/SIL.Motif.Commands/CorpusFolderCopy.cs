using SIL.Motif.Host;

namespace SIL.Motif.Commands;

/// <summary>Copies a project's <c>corpora</c> folder into a copy as independent bytes, so editing the copy never touches the original.</summary>
internal static class CorpusFolderCopy
{
    /// <summary>Called after each file is copied; a test hook that lets a test fail the copy part way.</summary>
    internal static readonly TestHook<Action<string>> FileCopied = new();

    /// <summary>The first symbolic link under <paramref name="root"/>, or null. Links are never followed.</summary>
    internal static string? FirstLink(string root)
    {
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
            foreach (var entry in new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null) return entry.FullName;
                if (entry is DirectoryInfo directory) pending.Push(directory.FullName);
            }
        return null;
    }

    /// <summary>Copies every file and folder of <paramref name="from"/> under <paramref name="to"/>.</summary>
    internal static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            File.Copy(file, target, overwrite: false);
            FileCopied.Value?.Invoke(target);
        }
    }
}
