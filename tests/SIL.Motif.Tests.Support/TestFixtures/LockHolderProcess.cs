using SIL.Motif.Contract.Settings;
using System.Diagnostics;
using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>A separate light process that holds one machine-wide worker lock, so a test can take the lock's owner away by killing it.</summary>
internal sealed class LockHolderProcess : IDisposable
{
    private readonly TestChild _process;
    private readonly Task<string> _output;
    private readonly Task<string> _error;
    private readonly string _readyFile;

    private LockHolderProcess(TestChild process, string readyFile)
    {
        _process = process;
        _readyFile = readyFile;
        _output = process.Output;
        _error = process.Error;
    }

    internal static LockHolderProcess Start(string lockName, string readyFile, string? releaseFile = null) =>
        Start(releaseFile is null ? ["hold-lock", lockName, readyFile] : ["hold-lock", lockName, readyFile, releaseFile],
            readyFile, []);

    /// <summary>A separate process that runs one whole-corpus job through the slot queue until told to end.</summary>
    internal static LockHolderProcess StartQueueRun(IReadOnlyList<string> slots, string batches, string readyFile,
        string releaseFile) =>
        Start(["queue-run", slots[0], slots[1], readyFile, releaseFile], readyFile,
            [(MotifSettings.ParserBatches.Name, batches)]);

    private static LockHolderProcess Start(IReadOnlyList<string> arguments, string readyFile,
        IReadOnlyList<(string Name, string Value)> environment)
    {
        var executable = BuildOutput.TestHelper;
        Assert.True(File.Exists(executable), "The test helper was not built beside the tests: " + executable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" })
            start.Environment[name] = TestTempDirectory.OriginalTempPath;
        start.Environment.Remove(MotifSettings.TempRoot);
        return new LockHolderProcess(TestChildren.StartResident(start), readyFile);
    }

    /// <summary>Waits until the holder owns the lock; fails at once with its output if it exits first.</summary>
    internal async Task WaitUntilHeldAsync()
    {
        await Wait.ForAsync(() => File.Exists(_readyFile) || _process.HasExited, Wait.Default);
        if (File.Exists(_readyFile)) return;
        if (!_process.HasExited) Assert.Fail("The lock holder did not take its lock within " + Wait.Default.TotalSeconds + " s.");
        await Wait.Bound(Task.WhenAll(_output, _error), "the exited lock holder output streams to drain", TimeSpan.FromSeconds(10));
        Assert.Fail("The lock holder exited with code " + _process.ExitCode + " before it held its lock." +
            Environment.NewLine + await _output + Environment.NewLine + await _error);
    }

    /// <summary>Waits for the holder to end after its release file appears, and fails with its output unless it ended cleanly.</summary>
    internal async Task AssertExitedCleanlyAsync()
    {
        await Wait.Bound(_process.Exited, "the lock holder process to exit", TimeSpan.FromSeconds(15));
        await Wait.Bound(Task.WhenAll(_output, _error), "the exited lock holder output streams to drain", TimeSpan.FromSeconds(10));
        Assert.True(_process.ExitCode == 0,
            "The lock holder exited with code " + _process.ExitCode + ". stdout: " + await _output + " stderr: " + await _error);
    }

    internal void Stop() => _process.Stop();

    public void Dispose() => _process.Dispose();
}
