using SIL.Motif.Contract.Settings;
using System.Globalization;
using System.Text;

namespace SIL.Motif.Worker;

/// <summary>What one runner start wrote about itself, kept under the worker root so a runner that died at start-up leaves a trace.</summary>
public sealed class RunnerStartLog
{
    private const string Folder = "runner-logs";
    private const string LatestPointer = "latest";
    private const int KeptFiles = 8;
    private const int CapBytes = 8 * 1024;
    private const int ErrorReserveBytes = 3 * 1024;
    private const int MessageBytes = 1024;
    private readonly string _path;
    private long _written;

    private RunnerStartLog(string path) => _path = path;

    /// <summary>The file this start writes.</summary>
    public string Path => _path;

    /// <summary>A new file name for one runner start under <paramref name="root"/>, after pruning older ones; null when the root cannot be written.</summary>
    public static string? Allocate(string root)
    {
        try
        {
            var directory = System.IO.Path.Combine(root, Folder);
            Directory.CreateDirectory(directory);
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles("runner-*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(KeptFiles - 1))
                TryDelete(old.FullName);
            return System.IO.Path.Combine(directory, "runner-" +
                DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", CultureInfo.InvariantCulture) + "-" +
                Guid.NewGuid().ToString("N")[..8] + ".log");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Records that <paramref name="path"/> is the start log of the runner just launched for <paramref name="root"/>.</summary>
    public static void RecordLaunch(string root, string path)
    {
        try
        {
            var pointer = System.IO.Path.Combine(root, Folder, LatestPointer);
            var temporary = pointer + "." + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(temporary, path);
            File.Move(temporary, pointer, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The start log of the runner last launched for <paramref name="root"/>, described; null when none was launched.</summary>
    public static string? DescribeLatestLaunch(string root)
    {
        try
        {
            var pointer = System.IO.Path.Combine(root, Folder, LatestPointer);
            return File.Exists(pointer) ? Describe(File.ReadAllText(pointer).Trim()) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The log this process writes: the file its launcher named, else a new one under <paramref name="root"/>; null when none can be written.</summary>
    public static RunnerStartLog? Open(string root) =>
        (MotifSettings.Text(MotifSettings.RunnerStartLog) is { Length: > 0 } named ? named : Allocate(root)) is { } path
            ? new RunnerStartLog(path)
            : null;

    /// <summary>Adds one line, leaving room for the error that may follow.</summary>
    public void Append(string line) => Write(line, CapBytes - ErrorReserveBytes);

    /// <summary>Adds the exception's type and message, then as much of its stack as fits, truncating rather than dropping.</summary>
    public void AppendError(Exception exception)
    {
        var message = exception.Message.ReplaceLineEndings(" ");
        Write("error: " + exception.GetType().FullName + ": " + Truncate(message, MessageBytes), CapBytes);
        if (exception.StackTrace is { } stack) Write("stack: " + stack.ReplaceLineEndings(" / "), CapBytes);
    }

    private void Write(string line, int limit)
    {
        try
        {
            var prefix = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + " ";
            var room = limit - _written - Encoding.UTF8.GetByteCount(prefix) - 1;
            if (room <= 0) return;
            var text = prefix + Truncate(line, (int)room) + "\n";
            File.AppendAllText(_path, text);
            _written += Encoding.UTF8.GetByteCount(text);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Truncate(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var end = Math.Max(0, maxBytes - 3);
        while (end > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, end)) > maxBytes - 3) end--;
        return text[..end] + "...";
    }

    /// <summary>The path and last lines of the one start log <paramref name="path"/>, or what its absence says.</summary>
    public static string Describe(string path, int lines = 6)
    {
        try
        {
            if (!File.Exists(path)) return path + " was not created";
            var tail = File.ReadAllLines(path).TakeLast(lines).ToList();
            return path + (tail.Count == 0 ? " is empty" : ": " + string.Join(" | ", tail.Select(Shown)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return path + " could not be read";
        }
    }

    // The error line keeps its type and message; other lines, a stack included, are cut short.
    private static string Shown(string line) =>
        line.Contains(" error: ", StringComparison.Ordinal) ? Truncate(line, 1400) : Truncate(line, 240);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
