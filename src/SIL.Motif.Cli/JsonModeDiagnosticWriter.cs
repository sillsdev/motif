using System.Globalization;
using System.Text;
using SIL.Motif.Commands;

namespace SIL.Motif.Cli;

/// <summary>
/// Stands in for <see cref="Console.Error"/> during a <c>--json</c> invocation so that real standard error carries only
/// the failure envelope: each line anything writes lands in the project's <c>.motif.log</c>, or in the machine log
/// under the runner root when the command names no project.
/// </summary>
internal sealed class JsonModeDiagnosticWriter(string? logPath) : TextWriter(CultureInfo.InvariantCulture)
{
    private readonly StringBuilder _line = new();
    private readonly object _gate = new();

    public override Encoding Encoding => Encoding.UTF8;

    /// <summary>
    /// The log for the project a command line names (<c>--project</c> or a <c>.fwdata</c> argument), else the machine
    /// log; a path that cannot be resolved falls back to the machine log, and failing that the writer discards.
    /// </summary>
    public static JsonModeDiagnosticWriter For(string[] args, string runnerRoot)
    {
        var at = Array.IndexOf(args, "--project");
        var project = at >= 0 && at + 1 < args.Length ? args[at + 1]
            : args.FirstOrDefault(argument => argument.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(project))
        {
            try { return new JsonModeDiagnosticWriter(ProjectDiagnosticLog.PathFor(project)); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
        }
        try { return new JsonModeDiagnosticWriter(ProjectDiagnosticLog.MachinePath(runnerRoot)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return new JsonModeDiagnosticWriter(null); }
    }

    public override void Write(char value)
    {
        lock (_gate)
        {
            if (value == '\n') Emit();
            else if (value != '\r') _line.Append(value);
        }
    }

    public override void Flush()
    {
        lock (_gate)
        {
            if (_line.Length > 0) Emit();
        }
    }

    private void Emit()
    {
        var text = _line.ToString();
        _line.Clear();
        if (logPath is null) return;
        try
        {
            var directory = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var stamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            File.AppendAllText(logPath, $"{stamp} {text}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A log that cannot be written drops the line: standard error must stay the envelope.
        }
    }
}
