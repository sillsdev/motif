using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Runs <c>Program.Run</c> in the test process with the same isolated environment <see cref="CliProcess"/> would give a
/// child, so a test that asserts only stdout, stderr, exit code and files does not pay for a process start. No call
/// starts a detached runner: queued work stays queued unless <see cref="RunDrainingAsync"/> drains it here.
/// </summary>
public static class CliInProcess
{
    public static CliProcessResult RunCommandLine(
        string workerRoot, string? parserPath, bool developerCommands, string commandLine)
    {
        return Run(workerRoot, parserPath, developerCommands, SplitCommandLine(commandLine));
    }

    public static CliProcessResult Run(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments)
    {
        var start = CliProcess.CreateStartInfo(workerRoot, parserPath, developerCommands);
        var result = Run(start, arguments);
        return new CliProcessResult(result.ExitCode, result.Output, result.Error);
    }

    /// <summary>The in-process counterpart of <see cref="CliProcess.RunAsync(string, string?, bool, string[])"/>.</summary>
    public static Task<CliProcessResult> RunAsync(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments)
    {
        var result = Run(CliProcess.CreateStartInfo(workerRoot, parserPath, developerCommands), arguments);
        return Task.FromResult(new CliProcessResult(result.ExitCode, result.Output, result.Error));
    }

    /// <summary>Runs the CLI with extra environment variables set.</summary>
    public static Task<CliProcessResult> RunAsync(
        string workerRoot, IReadOnlyDictionary<string, string> environment, params string[] arguments)
    {
        var start = CliProcess.CreateStartInfo(workerRoot, null, false, arguments);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        return Task.FromResult(RunStart(start));
    }

    /// <summary>The in-process counterpart of <see cref="CliProcess.RunAsync(ProcessStartInfo)"/>.</summary>
    public static Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo start) =>
        Task.FromResult(Run(start, ArgumentsOf(start)));

    /// <summary>Runs a command line with the environment of <paramref name="start"/>.</summary>
    public static (int ExitCode, string Output, string Error) RunCommandLine(ProcessStartInfo start, string commandLine) =>
        Run(start, SplitCommandLine(commandLine));

    public static (int ExitCode, string Output, string Error) Run(ProcessStartInfo start, params string[] arguments) =>
        Invoke(start, arguments, input: null, static (_, _) => { });

    /// <summary>
    /// Runs a start built for a process, taking its own arguments and environment; <paramref name="input"/> is what
    /// the command reads from standard input.
    /// </summary>
    public static CliProcessResult RunStart(ProcessStartInfo start, string? input = null)
    {
        var result = Invoke(start, ArgumentsOf(start), input, static (_, _) => { });
        return new CliProcessResult(result.ExitCode, result.Output, result.Error);
    }

    /// <summary>
    /// As <see cref="RunStart"/>, with the work the command queues drained by an <see cref="InProcessRunnerLauncher"/>
    /// under the start's worker root and parser, and finished before this returns. A verb that builds its own launcher
    /// (an Apply of pending changes) still starts the built runner, as it would from a process.
    /// </summary>
    public static async Task<(int ExitCode, string Output, string Error)> RunDrainingAsync(ProcessStartInfo start)
    {
        var parser = start.Environment.TryGetValue(PanGlossExecutable.PathVariable, out var named) && named is not null
            ? named : FakeParser.ExecutablePath;
        var root = start.Environment[MotifSettings.WorkerRoot]
            ?? throw new ArgumentException("The start names no worker root.", nameof(start));
        await using var runner = new InProcessRunnerLauncher(new JobRunnerLaunchOptions(root, parser), reconcileParkedJobs: true);
        using var worker = TestPoints.WorkerExecutable.Set(BuildOutput.Worker);
        var result = Invoke(start, ArgumentsOf(start), input: null, runner.Start, draining: true);
        await Wait.Bound(runner.WhenIdleAsync(), "the queued work to finish in the test process", TimeSpan.FromMinutes(5));
        return result;
    }

    private static string[] ArgumentsOf(ProcessStartInfo start) =>
        start.ArgumentList.Count > 0 ? [.. start.ArgumentList] : SplitCommandLine(start.Arguments);

    private static (int ExitCode, string Output, string Error) Invoke(
        ProcessStartInfo start, string[] arguments, string? input, Action<string, Action<string>?> startRunner,
        bool draining = false)
    {
        // A fault host or another working directory changes what a process does and nothing here.
        if (start.FileName == BuildOutput.FaultHost || start.WorkingDirectory.Length > 0)
            throw new ArgumentException("This start needs a process of its own.", nameof(start));
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in start.Environment)
            environment[entry.Key] = entry.Value;

        using var output = new StringWriter();
        using var error = new StringWriter();
        // On its own thread so that a command that hangs fails its test instead of hanging the test host.
        var run = Task.Factory.StartNew(() =>
        {
            // Some verbs build the process launcher themselves; only a draining call may leave a detached runner behind.
            using var noKick = TestPoints.SuppressKick.Set(!draining);
            using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(input ?? string.Empty));
            using var scope = InvocationOutput.Begin(error, NoticeMode.Text, stdin);
            return global::SIL.Motif.Cli.Program.Run(arguments, output, error, environment, startRunner);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (!((IAsyncResult)run).AsyncWaitHandle.WaitOne(CliProcess.Timeout))
            throw new TimeoutException($"motif {string.Join(' ', arguments)} ran past {CliProcess.Timeout}.");
        var exitCode = run.GetAwaiter().GetResult();
        return (exitCode, output.ToString(), error.ToString());
    }

    public static string[] SplitCommandLine(string commandLine)
    {
        var arguments = new List<string>();
        var token = new StringBuilder();
        var quoted = false;
        var hasToken = false;

        foreach (var character in commandLine)
        {
            if (character == '"')
            {
                quoted = !quoted;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (hasToken)
                {
                    arguments.Add(token.ToString());
                    token.Clear();
                    hasToken = false;
                }
            }
            else
            {
                token.Append(character);
                hasToken = true;
            }
        }

        if (quoted) throw new ArgumentException("A quoted CLI argument was not closed.", nameof(commandLine));
        if (hasToken) arguments.Add(token.ToString());
        return arguments.ToArray();
    }
}
