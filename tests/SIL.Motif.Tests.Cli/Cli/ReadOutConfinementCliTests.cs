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
}
