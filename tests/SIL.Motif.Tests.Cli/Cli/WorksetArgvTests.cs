using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class WorksetArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-workset-argv-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<CliProcessResult> Run(params string[] arguments)
    {
        Directory.CreateDirectory(_root);
        return await CliProcess.RunAsync(_root, null, false, arguments);
    }

    [Theory]
    [InlineData("workset", "build", "--project", "p.fwdata")]
    [InlineData("workset", "--project", "p.fwdata", "--hypothesis", "H-1")]
    [InlineData("workset", "build", "--project", "p.fwdata", "--hypothesis", "H-1", "--max", "many")]
    [InlineData("workset", "build", "--project", "p.fwdata", "--hypothesis", "H-1", "--touched")]
    public async Task ABadWorksetLineIsUsageNotACrash(params string[] arguments)
    {
        var result = await Run(arguments);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("workset build --project", result.Error + result.Output, StringComparison.Ordinal);
    }
}
