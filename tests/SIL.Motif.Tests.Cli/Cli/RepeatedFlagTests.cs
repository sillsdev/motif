using System.Text.Json;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class RepeatedFlagTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-repeated-flag-");

    public RepeatedFlagTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("--label a,b", "backlog", "add", "--project", "p.fwdata", "--title", "t", "--label", "a", "--label", "b")]
    [InlineData("--cite x,y", "backlog", "add", "--project", "p.fwdata", "--title", "t", "--cite", "x", "--cite", "y")]
    [InlineData("--blocked-by BI-1,BI-2", "backlog", "add", "--project", "p.fwdata", "--title", "t", "--blocked-by", "BI-1", "--blocked-by", "BI-2")]
    [InlineData("--add-words a,b", "selection", "set-default", "--project", "p.fwdata", "--name", "n", "--add-words", "a", "--add-words", "b")]
    [InlineData("--group form,readings", "query", "words", "--project", "p.fwdata", "--group", "form", "--group", "readings")]
    [InlineData("--pick a,b", "guide", "list", "--project", "p.fwdata", "--pick", "a", "--pick", "b")]
    [InlineData("--in corpus:a.txt,b.txt", "query", "words", "--in", "corpus:a.txt", "--in", "corpus:b.txt")]
    public void ARepeatedListFlagIsToldTheCommaForm(string commaForm, params string[] argv)
    {
        var message = Refusal(argv);

        Assert.Contains($"{commaForm.Split(' ')[0]} was given more than once; nothing was run.", message, StringComparison.Ordinal);
        Assert.EndsWith("separated by commas: " + commaForm, message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--project", "backlog", "list", "--project", "a.fwdata", "--project", "b.fwdata")]
    [InlineData("--label", "backlog", "list", "--project", "p.fwdata", "--label", "a", "--label", "b")]
    [InlineData("--json", "guide", "list", "--project", "p.fwdata", "--json")]
    [InlineData("--force", "guide", "list", "--project", "p.fwdata", "--force", "--force")]
    [InlineData("--where", "query", "entries", "--project", "p.fwdata", "--where", "gloss exists", "--where", "headword exists")]
    [InlineData("--expect-loss", "trial", "--project", "p.fwdata", "--expect-loss", "a", "--expect-loss", "b")]
    public void ARepeatedFlagThatTakesOneValueIsRefused(string flag, params string[] argv)
    {
        var message = Refusal(argv);

        Assert.Equal($"{flag} was given more than once; nothing was run. Give it once.", message);
    }

    [Theory]
    [InlineData("query", "forms", "--project", "p.fwdata", "--where", "kind=alternate", "--where", "change=d>r")]
    [InlineData("explain", "--project", "p.fwdata", "--word", "w", "--expect", "a", "--expect", "b")]
    [InlineData("job", "wait", "--project", "p.fwdata", "--job", "a", "--job", "b")]
    public void AFlagThatJoinsIsStillTakenTwice(params string[] argv)
    {
        var result = CliInProcess.Run(_root, null, true, [.. argv, "--json"]);

        Assert.DoesNotContain("was given more than once", result.Error + result.Output, StringComparison.Ordinal);
    }

    private string Refusal(string[] argv)
    {
        var result = CliInProcess.Run(_root, null, true, [.. argv, "--json"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(result.Output);
        using var envelope = JsonDocument.Parse(result.Error[result.Error.IndexOf('{')..]);
        return envelope.RootElement.GetProperty("message").GetString()!;
    }
}
