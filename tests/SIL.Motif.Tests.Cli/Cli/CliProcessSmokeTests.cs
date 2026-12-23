using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// One real <c>motif</c> process per verb family whose argv suites run in-process through <see cref="CliInProcess"/>:
/// the apphost starts, parses its arguments, reaches the verb and exits with the code and streams the suites assert.
/// </summary>
public sealed class CliProcessSmokeTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-cli-smoke-");

    public CliProcessSmokeTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task HelpListsCommandsFromARealProcess()
    {
        var result = await CliProcess.RunAsync(_root, null, false, "help");

        Assert.True(result.ExitCode == 0, result.FailureDetails);
        Assert.Contains("Open a project", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectTagRefusesAMissingProjectFromARealProcess()
    {
        var result = await CliProcess.RunAsync(_root, null, true,
            "project", "tag", "--project", Path.Combine(_root, "missing.fwdata"), "--json");

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.ExitCode);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public async Task TraceRefusesAMissingSavedTraceFromARealProcess()
    {
        var start = CliProcess.CreateStartInfo(_root, null, false,
            "explain", "--load", Path.Combine(_root, "missing-\u014B.trace.json"));
        // A console character set that cannot write U+014B.
        start.Environment["LC_ALL"] = "en_US.ISO-8859-1";

        var result = await CliProcess.RunAsync(start);

        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.NotFound), result.ExitCode);
        // Standard error is UTF-8 whatever character set the console has.
        Assert.Contains("missing-\u014B.trace.json", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JobsListAllAnswersFromARealProcess()
    {
        var result = await CliProcess.RunAsync(_root, null, true, "jobs", "list", "--all", "--json");

        Assert.True(result.ExitCode == 0, result.FailureDetails);
        Assert.Contains("jobs", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
