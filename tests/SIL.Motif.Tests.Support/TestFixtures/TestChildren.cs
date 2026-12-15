using System.Diagnostics;
using System.Text;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The one way a test runs a child to its end: contained, bounded, and reported only after both streams are drained.</summary>
public static class TestChildren
{
    // A hang guard, not a speed check: a loaded machine runs a real CLI slowly, so it is long and scaled.
    public static readonly TimeSpan CliDeadline = Wait.Scaled(TimeSpan.FromMinutes(30));

    /// <summary>Runs <paramref name="start"/> and returns its exit code and both streams; the root's end ends the run.</summary>
    /// <exception cref="TimeoutException">The child outlived <paramref name="deadline"/> and was killed with its group.</exception>
    public static CliProcessResult Run(ProcessStartInfo start, TimeSpan deadline, bool emptyInput = false)
    {
        using var job = PanGlossContainment.CreateJob(memoryLimitBytes: null);
        var outcome = new ChildProcesses(job)
            .RunAsync(Describe(start) with { Deadline = deadline, WaitForGroup = false, EmptyInput = emptyInput },
                CancellationToken.None)
            .GetAwaiter().GetResult();
        return outcome switch
        {
            ProcessOutcome.Exited exited => new CliProcessResult(exited.ExitCode, exited.StandardOutput, exited.StandardError),
            ProcessOutcome.TimedOut => throw new TimeoutException(
                $"{start.FileName} {string.Join(' ', start.ArgumentList)}{start.Arguments} did not exit within {deadline}."),
            ProcessOutcome.FailedToStart failed => throw new InvalidOperationException(
                $"Could not start {start.FileName}: {failed.Message}"),
            _ => throw new InvalidOperationException($"{start.FileName} could not be stopped cleanly: {outcome}"),
        };
    }

    /// <summary>Starts a child that outlives the call; stop it with <see cref="ResidentTestChild.Stop"/> or by disposing it.</summary>
    internal static ResidentTestChild StartResident(ProcessStartInfo start)
    {
        var job = PanGlossContainment.CreateJob(memoryLimitBytes: null);
        try { return new ResidentTestChild(job, new ChildProcesses(job).Start(Describe(start))); }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal static ProcessSpec Describe(ProcessStartInfo start)
    {
        var arguments = start.ArgumentList.ToList();
        if (!string.IsNullOrEmpty(start.Arguments)) arguments.AddRange(SplitArguments(start.Arguments));
        var current = Environment.GetEnvironmentVariables();
        var set = new Dictionary<string, string>(StringComparer.Ordinal);
        var remove = new List<string>();
        foreach (var (name, value) in start.Environment)
        {
            if (value is null) remove.Add(name);
            else if (!current.Contains(name) || !string.Equals((string?)current[name], value, StringComparison.Ordinal))
                set[name] = value;
        }
        foreach (string name in current.Keys)
            if (!start.Environment.ContainsKey(name)) remove.Add(name);
        return new ProcessSpec(start.FileName, arguments)
        {
            Environment = ProcessEnvironment.Inherit,
            EnvironmentSet = set,
            EnvironmentRemove = remove,
            WorkingDirectory = string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory,
        };
    }

    /// <summary>Splits a command line the way the Windows runtime does: spaces separate, double quotes group, backslashes count only before a quote.</summary>
    public static IReadOnlyList<string> SplitArguments(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var started = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\')
            {
                var slashes = 0;
                while (i < line.Length && line[i] == '\\') { slashes++; i++; }
                if (i < line.Length && line[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1) current.Append('"');
                    else inQuotes = !inQuotes;
                }
                else
                {
                    current.Append('\\', slashes);
                    i--;
                }
                started = true;
            }
            else if (c == '"') { inQuotes = !inQuotes; started = true; }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (started) result.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else { current.Append(c); started = true; }
        }
        if (started) result.Add(current.ToString());
        return result;
    }
}

/// <summary>A test child kept running until the test stops it; stopping ends its whole group.</summary>
internal sealed class ResidentTestChild : IDisposable
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);
    private readonly PanGlossContainmentJob _job;
    private readonly ResidentChild _child;
    private readonly Task<string> _output;
    private readonly Task<string> _error;

    internal ResidentTestChild(PanGlossContainmentJob job, ResidentChild child)
    {
        _job = job;
        _child = child;
        _output = new StreamReader(child.Output, Encoding.UTF8).ReadToEndAsync();
        _error = child.ReadStandardErrorAsync();
    }

    internal bool HasExited => _child.HasExited;

    internal int ExitCode => _child.ExitCode;

    internal Task<string> Output => _output;

    internal Task<string> Error => _error;

    /// <summary>Completes when the root has exited and its group is gone.</summary>
    internal Task Exited => _child.Exited;

    internal bool Stop() => _child.StopAsync(Grace).GetAwaiter().GetResult();

    public void Dispose()
    {
        Stop();
        _child.Dispose();
        _job.Dispose();
    }
}
