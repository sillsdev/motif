using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class CorpusScreenArgvTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-screen-argv-" + Guid.NewGuid().ToString("N"));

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
    [InlineData("query", "corpus", "screen")]
    [InlineData("query", "corpus", "screen", "--project", "p.fwdata", "--bogus")]
    [InlineData("query", "corpus", "screen", "--project", "p.fwdata", "--words-out")]
    public async Task ABadScreenLineIsUsageNotACrash(params string[] arguments)
    {
        var result = await Run(arguments);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("query corpus screen --project", result.Error + result.Output, StringComparison.Ordinal);
    }
}
