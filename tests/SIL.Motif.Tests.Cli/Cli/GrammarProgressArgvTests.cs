using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class GrammarProgressArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-grammar-progress-argv-" + Guid.NewGuid().ToString("N"));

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
    [InlineData("grammar", "progress")]
    [InlineData("grammar", "progress", "--project", "p.fwdata", "--limit", "3")]
    public async Task ABadGrammarProgressLineIsUsageNotACrash(params string[] arguments)
    {
        var result = await Run(arguments);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("grammar progress --project", result.Error + result.Output, StringComparison.Ordinal);
    }
}
