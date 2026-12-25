using System.Diagnostics;
using System.Text;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Processes;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The one way a test runs a child to its end: contained, bounded, and reported only after both streams are drained.</summary>
public static class TestChildren
{
    // A hang guard, not a speed check: a loaded machine runs a real CLI slowly, so it is long and scaled.
    public static readonly TimeSpan CliDeadline = Wait.Scaled(TimeSpan.FromMinutes(30));

    /// <summary>Runs <paramref name="start"/> and returns its exit code and both streams; the root's end ends the run.</summary>
    /// <exception cref="TimeoutException">The child outlived <paramref name="deadline"/> and was killed with its group; the message carries what it wrote.</exception>
    public static CliProcessResult Run(ProcessStartInfo start, TimeSpan deadline) =>
        RunAsync(start, deadline).GetAwaiter().GetResult();

    /// <summary>As <see cref="Run"/>; cancelling the token stops the child and its group, then throws <see cref="OperationCanceledException"/>.</summary>
    public static async Task<CliProcessResult> RunAsync(
        ProcessStartInfo start, TimeSpan deadline, CancellationToken cancellationToken = default)
    {
        using var job = PanGlossContainment.CreateJob(memoryLimitBytes: null);
        var outcome = await new ChildProcesses(job)
            .RunAsync(Describe(start) with { Deadline = deadline, WaitForGroup = false }, cancellationToken)
            .ConfigureAwait(false);
        return outcome switch
        {
            ProcessOutcome.Exited exited => new CliProcessResult(exited.ExitCode, exited.StandardOutput, exited.StandardError),
            ProcessOutcome.TimedOut timedOut => throw new TimeoutException(
                $"The child ({start.FileName} {string.Join(' ', start.ArgumentList)}{start.Arguments}) did not exit within {deadline}." +
                $"{Environment.NewLine}Standard error:{Environment.NewLine}{timedOut.StandardError}" +
                $"{Environment.NewLine}Standard output:{Environment.NewLine}{timedOut.StandardOutput}"),
            ProcessOutcome.Cancelled => throw new OperationCanceledException(cancellationToken),
            ProcessOutcome.FailedToStart failed => throw new InvalidOperationException(
                $"Could not start {start.FileName}: {failed.Message}"),
            _ => throw new InvalidOperationException($"{start.FileName} could not be stopped cleanly: {outcome}"),
        };
    }

    /// <summary>Starts a child that outlives the call; stop it with <see cref="TestChild.Stop"/> or by disposing it, <paramref name="keepInput"/> leaves its input open, <paramref name="interruptible"/> allows <see cref="TestChild.Interrupt"/>, and <paramref name="keepOutput"/> leaves its standard output undrained so the caller can stream it.</summary>
    public static TestChild Start(
        ProcessStartInfo start, bool keepInput = false, bool interruptible = false, bool keepOutput = false) =>
        StartResident(start, keepInput, interruptible, keepOutput);

    internal static TestChild StartResident(
        ProcessStartInfo start, bool keepInput = false, bool interruptible = false, bool keepOutput = false)
    {
        var job = PanGlossContainment.CreateJob(memoryLimitBytes: null);
        try
        {
            var spec = Describe(start) with { Interruptible = interruptible };
            return new TestChild(job, new ChildProcesses(job).Start(spec), keepInput, keepOutput, spec.StreamEncoding);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    /// <summary>The start of one named test in another test host, with the parent run's sharding and ICU settings removed.</summary>
    public static ProcessStartInfo DotnetTestStartInfo(string projectPath, string filter)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new InvalidOperationException("The test configuration directory is missing.");
        var start = NewDotnetHostStartInfo();
        start.ArgumentList.Add("test");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add(configuration);
        start.ArgumentList.Add("--no-build");
        start.ArgumentList.Add("--no-restore");
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add(filter);
        return start;
    }

    /// <summary>The start of one named test directly via <c>dotnet vstest</c>, skipping MSBuild evaluation with the same scrubbed environment.</summary>
    public static ProcessStartInfo DotnetVsTestStartInfo(string assemblyPath, string filter)
    {
        var start = NewDotnetHostStartInfo();
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(assemblyPath);
        start.ArgumentList.Add("/TestCaseFilter:" + filter);
        return start;
    }

    private static ProcessStartInfo NewDotnetHostStartInfo()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value is not null) start.Environment[name] = value;
        }
        start.Environment.Remove("ICU_DATA");
        // The child redirects its own temporary directory, so it starts from the real one rather than this run's root.
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" })
            start.Environment[name] = TestTempDirectory.OriginalTempPath;
        start.Environment.Remove(MotifSettings.TempRoot);
        // The child names one test; a shard of the parent run would filter that class out.
        start.Environment.Remove(ShardedTestFramework.ShardVariable);
        start.Environment.Remove(TestClassSelection.Variable);
        return start;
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
            // Motif's CLI writes UTF-8, so a Windows reader must not use the console code page.
            StreamEncoding = start.StandardOutputEncoding ?? new UTF8Encoding(false),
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
public sealed class TestChild : IDisposable
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);
    private readonly PanGlossContainmentJob _job;
    private readonly ResidentChild _child;
    private readonly Task<string>? _output;
    private readonly Task<string> _error;
    private readonly Encoding _outputEncoding;
    private readonly bool _keepInput;
    private readonly bool _keepOutput;
    private StreamReader? _outputReader;
    private bool _outputStreamTaken;

    internal TestChild(
        PanGlossContainmentJob job,
        ResidentChild child,
        bool keepInput,
        bool keepOutput = false,
        Encoding? outputEncoding = null)
    {
        _job = job;
        _child = child;
        // A tool or test host reads an empty standard input of its own, never the caller's.
        if (!keepInput) child.Input.Dispose();
        _keepInput = keepInput;
        _keepOutput = keepOutput;
        _outputEncoding = outputEncoding ?? Encoding.UTF8;
        _output = keepOutput ? null : new StreamReader(child.Output, _outputEncoding).ReadToEndAsync();
        _error = child.ReadStandardErrorAsync();
    }

    /// <summary>The child's operating-system process id, for a test that checks which process another one handed work to.</summary>
    public int Id => _child.Id;

    /// <summary>The child's standard input, open only when the child was started with keepInput.</summary>
    public Stream Input => _keepInput ? _child.Input : throw new InvalidOperationException("The child was started without keepInput, so its standard input is closed.");

    /// <summary>The child's raw standard output stream, open only when the child was started with keepOutput.</summary>
    public Stream OutputStream
    {
        get
        {
            if (!_keepOutput)
                throw new InvalidOperationException("The child was started without keepOutput, so its standard output is already being drained.");
            if (_outputReader is not null)
                throw new InvalidOperationException("Standard output is already being read through ReadOutputLineAsync or ReadOutputToEndAsync.");
            _outputStreamTaken = true;
            return _child.Output;
        }
    }

    public bool HasExited => _child.HasExited;

    public int ExitCode => _child.ExitCode;

    public Task<string> Output => _output ?? throw new InvalidOperationException("The child was started with keepOutput, so its standard output is read by the caller.");

    public Task<string> Error => _error;

    /// <summary>Reads one line from standard output when the child was started with keepOutput.</summary>
    public Task<string?> ReadOutputLineAsync(CancellationToken cancellationToken = default)
    {
        var reader = GetOutputReader();
        return cancellationToken.CanBeCanceled ? reader.ReadLineAsync(cancellationToken).AsTask() : reader.ReadLineAsync();
    }

    /// <summary>Reads the rest of standard output to the end when the child was started with keepOutput.</summary>
    public Task<string> ReadOutputToEndAsync(CancellationToken cancellationToken = default)
    {
        var reader = GetOutputReader();
        return cancellationToken.CanBeCanceled ? reader.ReadToEndAsync(cancellationToken) : reader.ReadToEndAsync();
    }

    private StreamReader GetOutputReader()
    {
        if (!_keepOutput)
            throw new InvalidOperationException("The child was started without keepOutput, so its standard output is already being drained.");
        if (_outputStreamTaken)
            throw new InvalidOperationException("Standard output was already taken through OutputStream.");
        return _outputReader ??= new StreamReader(_child.Output, _outputEncoding, detectEncodingFromByteOrderMarks: true, bufferSize: -1, leaveOpen: true);
    }

    /// <summary>Completes when the root has exited and its group is gone.</summary>
    public Task Exited => _child.Exited;

    public Task WaitForExitAsync() => _child.Exited;

    /// <summary>Sends an interrupt signal (<c>SIGINT</c> on Unix, <c>Ctrl+Break</c> on Windows) to the running child; returns false when already exited or disposed.</summary>
    public bool Interrupt() => _child.Interrupt();

    /// <summary>Stops the child and its whole group; false when either outlived the grace period.</summary>
    public bool Stop() => _child.StopAsync(Grace).GetAwaiter().GetResult();

    public void Kill() => Stop();

    public void Dispose()
    {
        Stop();
        _child.Dispose();
        _job.Dispose();
    }
}
