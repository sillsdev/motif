using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class GrammarProgressArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-grammar-progress-argv-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<CliProcessResult> Run(params string[] arguments)
    {
        Directory.CreateDirectory(_root);
        return await CliInProcess.RunAsync(_root, null, false, arguments);
    }

    [Theory]
    [InlineData("grammar", "progress")]
    [InlineData("grammar", "progress", "--project", "p.fwdata", "--top", "3")]
    public async Task ABadGrammarProgressLineIsUsageNotACrash(params string[] arguments)
    {
        var result = await Run(arguments);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("grammar progress --project", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeltaWithoutSinceNamesWhatItNeeds()
    {
        var result = await Run("grammar", "progress", "--project", "p.fwdata", "--delta");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--delta needs --since", result.Error + result.Output, StringComparison.Ordinal);
    }
}
