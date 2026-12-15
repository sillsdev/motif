using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Processes;

/// <summary>Runs a short helper program (an installer client, <c>ps</c>, <c>ioreg</c>) to its end under the same containment as every other child.</summary>
internal static class ToolRun
{
    /// <summary>Runs the tool with no input and a deadline; the call returns once the tool and its group are gone, unless the spec waits for the root only.</summary>
    internal static ProcessOutcome Run(ProcessSpec spec)
    {
        if (spec.Deadline is null) throw new ArgumentException("A tool run needs a deadline.", nameof(spec));
        using var job = PanGlossContainment.CreateJob(memoryLimitBytes: null);
        return new ChildProcesses(job).RunAsync(spec, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>The tool's standard output and error when it exits 0; an <see cref="IOException"/> naming the tool for any other end.</summary>
    internal static string RunToSuccess(string label, ProcessSpec spec)
    {
        switch (Run(spec))
        {
            case ProcessOutcome.Exited { ExitCode: 0 } exited:
                return exited.StandardOutput;
            case ProcessOutcome.Exited exited:
                var text = (exited.StandardError + exited.StandardOutput).Trim();
                throw new IOException($"{label} exited with {exited.ExitCode}: " + (text.Length > 400 ? text[..400] + "..." : text));
            case ProcessOutcome.TimedOut timedOut:
                throw new IOException($"{label} did not exit within {timedOut.Deadline.TotalSeconds:0} seconds.");
            case ProcessOutcome.FailedToStart failed:
                throw new IOException($"Could not start {label}: {failed.Message}");
            default:
                throw new IOException($"{label} could not be stopped cleanly.");
        }
    }
}
