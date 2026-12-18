using System.Diagnostics;

namespace SIL.Motif.Host.Processes;

/// <summary>Which variables a child sees: PanGloss's fixed allowlist, or everything this process has.</summary>
internal enum ProcessEnvironment
{
    PanGlossAllowlist,
    Inherit,
}

/// <summary>What to run, as data; the module alone decides how it is started, contained, waited on and killed.</summary>
internal sealed record ProcessSpec(string Executable, IReadOnlyList<string> Arguments)
{
    internal ProcessEnvironment Environment { get; init; } = ProcessEnvironment.PanGlossAllowlist;

    internal string? WorkingDirectory { get; init; }

    /// <summary>Variables dropped from an inherited environment.</summary>
    internal IReadOnlyList<string> EnvironmentRemove { get; init; } = [];

    /// <summary>Variables set over an inherited environment.</summary>
    internal IReadOnlyDictionary<string, string>? EnvironmentSet { get; init; }

    /// <summary>Wall-clock allowance for <see cref="ChildProcesses.RunAsync"/>; null means none.</summary>
    internal TimeSpan? Deadline { get; init; }

    /// <summary>False for a third-party tool: the run ends when its root exits, and a helper it leaves running is not waited for.</summary>
    internal bool WaitForGroup { get; init; } = true;

    /// <summary>How both output streams are decoded; null uses UTF-8 under <see cref="ProcessEnvironment.PanGlossAllowlist"/> or on Unix, and the console code page on Windows under <see cref="ProcessEnvironment.Inherit"/>.</summary>
    internal System.Text.Encoding? StreamEncoding { get; init; }

    /// <summary>Called with the process id once the child exists and before anything waits on it.</summary>
    internal Action<int>? Started { get; init; }

    /// <summary>Leaves standard output and error inherited by the child instead of capturing them.</summary>
    internal bool InheritOutput { get; init; }

    /// <summary>Allows <see cref="ResidentChild.Interrupt"/> to send <c>SIGINT</c> on Unix or <c>Ctrl+Break</c> on Windows (sharing the caller's console on Windows).</summary>
    internal bool Interruptible { get; init; }

    /// <summary>The same command line as a start description, for the records that note what was run.</summary>
    internal ProcessStartInfo ToStartInfo() => Describe(redirectInput: false);

    internal ProcessStartInfo Describe(bool redirectInput)
    {
        var startInfo = new ProcessStartInfo(Executable)
        {
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = !InheritOutput,
            RedirectStandardError = !InheritOutput,
            UseShellExecute = false,
            CreateNoWindow = !Interruptible,
        };
        if (Environment == ProcessEnvironment.PanGlossAllowlist) PanGloss.PanGlossProcessEnvironment.Configure(startInfo);
        foreach (var name in EnvironmentRemove) startInfo.Environment.Remove(name);
        if (EnvironmentSet is not null)
            foreach (var (name, value) in EnvironmentSet) startInfo.Environment[name] = value;
        if (WorkingDirectory is not null) startInfo.WorkingDirectory = WorkingDirectory;
        if (StreamEncoding is not null)
        {
            startInfo.StandardOutputEncoding = StreamEncoding;
            startInfo.StandardErrorEncoding = StreamEncoding;
        }
        foreach (var argument in Arguments) startInfo.ArgumentList.Add(argument);
        if (InheritOutput)
        {
            // Inherited streams cannot carry a non-null encoding; starting the process throws otherwise.
            startInfo.StandardOutputEncoding = null;
            startInfo.StandardErrorEncoding = null;
        }
        return startInfo;
    }
}
