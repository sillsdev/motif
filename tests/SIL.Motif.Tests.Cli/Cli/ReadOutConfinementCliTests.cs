using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The CLI with <c>--autonomous</c> is an agent: its <c>--out</c> stays inside the allowed roots; without the flag it is a person.</summary>
public sealed class ReadOutConfinementCliTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("motif-out", "motif-out-cli-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "motif-out-cli-" + Guid.NewGuid().ToString("N"));

    public ReadOutConfinementCliTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (Directory.Exists(_outside)) Directory.Delete(_outside, true);
    }

    // An agent at the CLI sets MOTIF_AUTONOMOUS=1; a read verb takes it from the environment.
    private (int ExitCode, string Output, string Error) Run(params string[] arguments)
    {
        var autonomous = arguments.Contains("--autonomous");
        var start = CliProcess.CreateStartInfo(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, true);
        if (autonomous) start.Environment["MOTIF_AUTONOMOUS"] = "1";
        return CliInProcess.Run(start, [.. arguments.Where(argument => argument != "--autonomous"), "--json"]);
    }

    [Fact]
    public void AnAutonomousOutsideTheRootsIsRefusedWhileAPersonMayWriteThere()
    {
        var file = Path.Combine(_outside, "m.json");
        var refused = Run("parsimony", "measures", "--project", "p.fwdata", "--out", file, "--autonomous");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.True((refused.Output + refused.Error).Contains("read.out-outside-allowed-roots", StringComparison.Ordinal), refused.Output + refused.Error);
        Assert.False(File.Exists(file));
        Assert.Equal(0, Run("parsimony", "measures", "--project", "p.fwdata", "--out", file).ExitCode);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void AnAutonomousWriteReceiptOrPhonologyOutOutsideTheRootsIsRefused()
    {
        var receipt = Path.Combine(_outside, "receipt.json");
        var refused = Run("proposal", "trial", "pid", "--project", "p.fwdata", "--max-doubled", "0", "--write-receipt", receipt, "--autonomous");
        Assert.True((refused.Output + refused.Error).Contains("outside the folders an agent may write to", StringComparison.Ordinal), refused.Output + refused.Error);
        Assert.False(Directory.Exists(_outside));
    }

    // The project does not exist, so any other code means the command read before it judged the destination.
    [Theory]
    [InlineData("proposal", "trial", "pid", "--max-doubled", "0")]
    [InlineData("proposal", "show", "pid")]
    [InlineData("proposal", "list")]
    [InlineData("citations")]
    [InlineData("log")]
    [InlineData("warnings")]
    [InlineData("grammar", "check")]
    [InlineData("grammar", "progress")]
    [InlineData("guide", "list")]
    [InlineData("guide", "show")]
    [InlineData("guide", "check")]
    [InlineData("hypothesis", "neighbours")]
    [InlineData("hypothesis", "report")]
    [InlineData("parsimony", "expectations")]
    [InlineData("query", "affected")]
    [InlineData("query", "guide")]
    [InlineData("backlog", "export")]
    public void AForbiddenOutIsRefusedBeforeAnythingIsRead(params string[] command)
    {
        var file = Path.Combine(_outside, "o.jsonl");
        var refused = Run([.. command, "--project", "absent.fwdata", "--out", file, "--autonomous"]);
        Assert.Contains("read.out-outside-allowed-roots", refused.Output + refused.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExistingTrialFileWithoutForceIsRefusedBeforeAnythingIsRead()
    {
        var file = Path.Combine(_root, "there.jsonl");
        File.WriteAllText(file, "mine");
        var refused = Run(["proposal", "trial", "pid", "--max-doubled", "0", "--project", "absent.fwdata", "--out", file]);
        Assert.Contains("exists. Pass --force", refused.Output + refused.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAutonomousForceKeepsAForeignFileAndAllowsAMotifFile()
    {
        var foreign = Path.Combine(_root, "foreign.json");
        File.WriteAllText(foreign, "mine");
        var refused = Run("parsimony", "measures", "--project", "p.fwdata", "--out", foreign, "--force", "--autonomous");
        Assert.Contains("read.out-not-motif-file", refused.Output + refused.Error, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(foreign));
        var own = Path.Combine(_root, "own.json");
        Assert.Equal(0, Run("parsimony", "measures", "--project", "p.fwdata", "--out", own, "--autonomous").ExitCode);
        Assert.Equal(0, Run("parsimony", "measures", "--project", "p.fwdata", "--out", own, "--force", "--autonomous").ExitCode);
    }

    [Fact]
    public void AnAutonomousOutsideInputReadIsRefusedWhileAPersonIsNotConfined()
    {
        Directory.CreateDirectory(_outside);
        var secret = Path.Combine(_outside, "secret.txt");
        File.WriteAllText(secret, "SECRET_CLI_CANARY");

        var refusedExplain = Run("explain", "--load", secret, "--autonomous");
        Assert.NotEqual(0, refusedExplain.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedExplain.Output + refusedExplain.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLI_CANARY", refusedExplain.Output + refusedExplain.Error, StringComparison.Ordinal);

        var refusedActivity = Run("activity", "--log", secret, "--autonomous");
        Assert.NotEqual(0, refusedActivity.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedActivity.Output + refusedActivity.Error, StringComparison.Ordinal);

        var refusedCoverage = Run("coverage", "--project", "absent.fwdata", "--ledger", secret, "--sidecar", secret, "--frequency", secret, "--autonomous");
        Assert.NotEqual(0, refusedCoverage.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedCoverage.Output + refusedCoverage.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLI_CANARY", refusedCoverage.Output + refusedCoverage.Error, StringComparison.Ordinal);

        var personExplain = Run("explain", "--load", secret);
        Assert.DoesNotContain("read.input-outside-allowed-roots", personExplain.Output + personExplain.Error, StringComparison.Ordinal);

        var refusedProposalTrial = Run("proposal", "trial", "p1", "--project", "absent.fwdata", "--refresh-report", "--expect-loss", secret, "--autonomous");
        Assert.NotEqual(0, refusedProposalTrial.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedProposalTrial.Output + refusedProposalTrial.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLI_CANARY", refusedProposalTrial.Output + refusedProposalTrial.Error, StringComparison.Ordinal);

        var refusedAssess = Run("assess", "absent.fwdata", "--words", secret, "--autonomous");
        Assert.NotEqual(0, refusedAssess.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedAssess.Output + refusedAssess.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLI_CANARY", refusedAssess.Output + refusedAssess.Error, StringComparison.Ordinal);

        var refusedBatch = Run("compose-batch", "--draft", "d1", "--project", "absent.fwdata", "--intents", secret, "--autonomous");
        Assert.NotEqual(0, refusedBatch.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedBatch.Output + refusedBatch.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CLI_CANARY", refusedBatch.Output + refusedBatch.Error, StringComparison.Ordinal);

        var missingOutside = Path.Combine(_outside, "does-not-exist.png");
        var refusedPicture = Run("proposal", "picture", "add", "p1", "--project", "absent.fwdata", "--file", missingOutside, "--autonomous");
        Assert.NotEqual(0, refusedPicture.ExitCode);
        Assert.Contains("read.input-outside-allowed-roots", refusedPicture.Output + refusedPicture.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_outside, refusedPicture.Output + refusedPicture.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("does not exist", refusedPicture.Output + refusedPicture.Error, StringComparison.Ordinal);

        var dashLink = Path.Combine(_root, "-");
        if (TryCreateFileSymlink(dashLink, secret))
        {
            var refusedDash = Run("compose-batch", "--draft", "d1", "--project", "absent.fwdata", "--intents", dashLink, "--autonomous");
            Assert.NotEqual(0, refusedDash.ExitCode);
            Assert.Contains("read.input-outside-allowed-roots", refusedDash.Output + refusedDash.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET_CLI_CANARY", refusedDash.Output + refusedDash.Error, StringComparison.Ordinal);
        }
    }

    private static bool TryCreateFileSymlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { return false; }
    }
}
