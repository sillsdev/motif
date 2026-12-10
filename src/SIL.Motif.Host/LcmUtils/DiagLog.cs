using System.Diagnostics;

namespace SIL.Motif.Host.LcmUtils;

public static class DiagLog
{
    public static void Write(string what)
    {
        var file = Environment.GetEnvironmentVariable("MOTIF_DIAG_LOG");
        if (string.IsNullOrEmpty(file)) return;
        try { File.AppendAllText(file, $"{DateTime.UtcNow:HH:mm:ss.fff} pid={Environment.ProcessId} thread={Environment.CurrentManagedThreadId} {what}\n"); }
        catch (IOException) { }
    }

    public static void Holders(string path)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MOTIF_DIAG_LOG"))) return;
        try
        {
            var full = Path.GetFullPath(path);
            if (OperatingSystem.IsLinux())
            {
                foreach (var process in Directory.EnumerateDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(process), out var id)) continue;
                    try
                    {
                        foreach (var fd in Directory.EnumerateFileSystemEntries(process + "/fd"))
                            if (new FileInfo(fd).LinkTarget == full)
                                Write($"holder pid={id} fd={Path.GetFileName(fd)} cmd={File.ReadAllText(process + "/cmdline").Replace('\0', ' ')}");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
                return;
            }
            var start = new ProcessStartInfo("lsof") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add("-F");
            start.ArgumentList.Add("pcfn");
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(full);
            using var lsof = Process.Start(start)!;
            var output = lsof.StandardOutput.ReadToEnd().Replace('\n', ' ');
            lsof.WaitForExit(5000);
            Write("holders lsof: " + output);
        }
        catch (Exception exception) { Write("holders failed: " + exception.Message); }
    }
}
