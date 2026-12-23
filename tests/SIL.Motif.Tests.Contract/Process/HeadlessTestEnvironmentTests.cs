using System.Diagnostics;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Process;

public sealed class HeadlessTestEnvironmentTests
{
    [RequiresLinuxTheory]
    [InlineData("test.ps1", "$repoRoot = $PSScriptRoot", "Start-Process -FilePath $command")]
    [InlineData("textediting/test.ps1", "$projectPath = Join-Path", "& dotnet @testArguments")]
    public void TestScriptClearsLinuxDisplayVariablesBeforeStartingTests(string path, string startupMarker,
        string launchMarker)
    {

        var root = Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));
        var script = File.ReadAllText(Path.Combine(root, path));
        var startupEnd = script.IndexOf(startupMarker, StringComparison.Ordinal);
        var testLaunch = script.IndexOf(launchMarker, StringComparison.Ordinal);
        Assert.True(startupEnd > 0 && testLaunch > startupEnd, "The startup probe must precede test launches.");

        var start = new ProcessStartInfo("pwsh");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script[..startupEnd] + "\n" +
            "if (Test-Path Env:DISPLAY) { throw 'DISPLAY remains set' }\n" +
            "if (Test-Path Env:WAYLAND_DISPLAY) { throw 'WAYLAND_DISPLAY remains set' }");
        start.Environment["DISPLAY"] = ":test";
        start.Environment["WAYLAND_DISPLAY"] = "wayland-test";

        var result = ToolProcess.Run(start);

        Assert.True(result.ExitCode == 0, $"The test startup retained a display variable: {result.Error}");
    }
}
