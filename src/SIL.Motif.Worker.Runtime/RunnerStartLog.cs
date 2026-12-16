using System.Globalization;

namespace SIL.Motif.Worker;

/// <summary>What one runner start wrote about itself, kept under the worker root so a runner that died at start-up leaves a trace.</summary>
public sealed class RunnerStartLog
{
    private const string Folder = "runner-logs";
    private const int KeptFiles = 8;
    private const int CapBytes = 8 * 1024;
    private readonly string _path;
    private long _written;

    private RunnerStartLog(string path) => _path = path;

    /// <summary>The file this start writes.</summary>
    public string Path => _path;

    /// <summary>Starts this runner's log and prunes older ones; null when the root cannot be written, as the log is best effort.</summary>
    public static RunnerStartLog? Open(string root)
    {
        try
        {
            var directory = System.IO.Path.Combine(root, Folder);
            Directory.CreateDirectory(directory);
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles("runner-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(KeptFiles - 1))
                TryDelete(old.FullName);
            var name = "runner-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" +
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".log";
            return new RunnerStartLog(System.IO.Path.Combine(directory, name));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Adds one line, stopping once the file holds a few kilobytes.</summary>
    public void Append(string line)
    {
        try
        {
            var text = DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line + "\n";
            if (_written + text.Length > CapBytes) return;
            File.AppendAllText(_path, text);
            _written += text.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The newest start's file and its last lines, or null when no runner has logged under <paramref name="root"/>.</summary>
    public static string? Describe(string root, int lines = 6)
    {
        try
        {
            var directory = System.IO.Path.Combine(root, Folder);
            if (!Directory.Exists(directory)) return null;
            var newest = new DirectoryInfo(directory).EnumerateFiles("runner-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            if (newest is null) return null;
            var tail = File.ReadAllLines(newest.FullName).TakeLast(lines);
            return newest.FullName + ": " + string.Join(" | ", tail);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
