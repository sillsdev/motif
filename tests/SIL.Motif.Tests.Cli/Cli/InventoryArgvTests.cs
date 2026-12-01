using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class InventoryArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-inventory-argv-" + Guid.NewGuid().ToString("N"));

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
    [InlineData("inventory")]
    [InlineData("inventory", "extra", "--project", "p.fwdata")]
    [InlineData("inventory", "--project", "p.fwdata", "--page")]
    [InlineData("inventory", "--project", "p.fwdata", "--touched")]
    public async Task ABadInventoryLineIsUsageNotACrash(params string[] arguments)
    {
        var result = await Run(arguments);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("inventory --project", result.Error + result.Output, StringComparison.Ordinal);
    }
}
