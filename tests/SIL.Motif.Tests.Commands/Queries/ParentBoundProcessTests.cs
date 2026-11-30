using System.Diagnostics;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The PanGloss batch child of a query dies with the query (issue 663), whichever way the query stops.</summary>
public sealed class ParentBoundProcessTests
{
    private static bool Alive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static bool WaitUntil(Func<bool> done, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (done()) return true;
            Thread.Sleep(100);
        }
        return done();
    }

    [Fact]
    public void TheChildDiesWhenItsParentIsKilled()
    {
        if (OperatingSystem.IsWindows()) return; // Windows binds the child to a Job Object, which only a real parent exit proves.
        using var parent = Process.Start("sleep", "300")!;
        // A long sleep stands in for pangloss batch.
        var start = new ProcessStartInfo("sleep") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("301");
        using var bound = ParentBoundProcess.Start(start, parent.Id);
        var wrapperId = bound.Process.Id;
        Thread.Sleep(500);
        var children = Directory.EnumerateDirectories("/proc").Select(Path.GetFileName)
            .Where(name => int.TryParse(name, out _) && File.Exists($"/proc/{name}/stat")
                && File.ReadAllText($"/proc/{name}/stat").Split(')')[^1].Trim().Split(' ')[1] == wrapperId.ToString()
                && File.ReadAllText($"/proc/{name}/cmdline").StartsWith("sleep\0301"))
            .Select(name => int.Parse(name!)).ToList();
        var child = Assert.Single(children);
        Assert.True(Alive(child));

        parent.Kill();
        parent.WaitForExit();

        Assert.True(WaitUntil(() => bound.Process.HasExited, 10), "the wrapper ends when its parent is gone");
        Assert.True(WaitUntil(() => !Alive(child), 10), "the child ends when its parent is gone");
    }

    [Fact]
    public void AChildThatFinishesReturnsItsExitCodeAndOutputWhileItsParentLives()
    {
        if (OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("echo out; echo err >&2; exit 7");
        using var bound = ParentBoundProcess.Start(start);
        var output = bound.Process.StandardOutput.ReadToEnd();
        var error = bound.Process.StandardError.ReadToEnd();
        bound.Process.WaitForExit();
        Assert.Equal(7, bound.Process.ExitCode);
        Assert.Equal("out", output.Trim());
        Assert.Equal("err", error.Trim());
    }
}
