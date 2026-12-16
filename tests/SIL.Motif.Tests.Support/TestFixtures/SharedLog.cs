namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Reads a log that a fake child process is still appending to.</summary>
public static class SharedLog
{
    /// <summary>The open mode a reader uses: it must not deny the writer's handle, and must accept a writer already open.</summary>
    public const FileShare ReaderShare = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>Reads every line, or none when the log does not exist yet.</summary>
    public static string[] ReadLines(string path)
    {
        if (!File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, ReaderShare);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines.ToArray();
    }
}
