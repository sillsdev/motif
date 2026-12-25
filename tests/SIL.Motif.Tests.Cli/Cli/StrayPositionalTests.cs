using SIL.Motif.Host;
using System.Text.RegularExpressions;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>Each released usage form with one extra positional word is a usage error naming the word; the form itself is not.</summary>
public sealed class StrayPositionalTests : IDisposable
{
    private const string Stray = "strayword";

    private readonly string _root = Directory.CreateTempSubdirectory("stray-positional").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static bool Released(CommandDescriptor command) =>
        CommandSurfacePolicy.FromEnvironment(null).IsAvailable(command);

    // A usage line's argv, one per OR alternative, with each placeholder filled and the optional parts left out.
    private static IEnumerable<(string Alternative, string[] Argv)> Forms(string line) =>
        line.Split(" OR ").Select(alternative => alternative.Replace("Usage: ", string.Empty)).Select(alternative =>
        {
            var text = alternative.StartsWith("motif ") ? alternative[6..] : alternative;
            return (text, Words(text));
        });

    private static string[] Words(string alternative)
    {
        // Prose naming the flag another one stands in for is not a second use of it.
        alternative = Regex.Replace(alternative.Split("   ")[0], @" in place of --\S+", string.Empty);
        var tokens = Regex.Matches(alternative, @"'[^']*'|""[^""]*""|<[^>]*>(?::<[^>]*>)?|\S+").Select(match => match.Value).ToList();
        var words = new List<string>();
        var depth = 0;
        var skipNext = false;
        foreach (var token in tokens)
        {
            // The second spelling of a value, `<file.md | ->`, is not another word.
            if (skipNext) { skipNext = false; continue; }
            if (token == "|" && depth == 0) { skipNext = true; continue; }
            var opens = token.Count(c => c is '[' or '(');
            var closes = token.Count(c => c is ']' or ')');
            if (depth == 0 && !token.StartsWith('[') && !token.StartsWith('(') && token is not ("|" or "OR" or "," or "or" or "in" or "place" or "of"))
                words.Add(Regex.Replace(token.Trim('\'', '"'), @"^<.*>(\.\.\.)?$", "x").Replace("|", "x"));
            depth += opens - closes;
            if (depth < 0) depth = 0;
        }
        return [.. words];
    }

    // The words the parser keeps as positionals: a flag takes the next word unless that is another flag.
    private static int Positionals(string[] argv)
    {
        var count = 0;
        for (var i = 0; i < argv.Length; i++)
        {
            if (!argv[i].StartsWith("--")) count++;
            else if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--")) i++;
        }
        return count;
    }

    private static int LeadingWords(string[] argv) => argv.TakeWhile(word => !word.StartsWith('-') && word != "x").Count();

    public static IEnumerable<object[]> ReleasedForms() =>
        CommandCatalog.CliCommands.Where(Released).SelectMany(command =>
        {
            var usageLines = command.Cli!.UsageLines.Where(line => CliPositionalArity.IsUsageOf(command, line)).ToArray();
            return usageLines.SelectMany(Forms).Where(form => form.Argv.Length > 0 && form.Argv[0] == command.Cli.Verb.Split(' ')[0])
                .Select(form => (
                    Command: command.Name,
                    form.Argv,
                    FormMax: command.Cli.Syntax is not null && usageLines.Length == 1 && !usageLines[0].Contains(" OR ", StringComparison.Ordinal)
                        ? CliPositionalArity.MaxForDescriptor(command)
                        : CliPositionalArity.MaxOfAlternative(form.Alternative)));
        })
        .DistinctBy(entry => (entry.Command, string.Join('\0', entry.Argv), entry.FormMax))
        .Select(entry => new object[] { entry.Command, entry.Argv, entry.FormMax });

    private int Run(string[] argv, out string error)
    {
        var errors = new StringWriter();
        var environment = new Dictionary<string, string?> { [MotifSettings.WorkerRoot] = _root };
        var exit = global::SIL.Motif.Cli.Program.Run(argv, new StringWriter(), errors, environment, (_, _) => { });
        error = errors.ToString();
        return exit;
    }

    [Theory]
    [MemberData(nameof(ReleasedForms))]
    public void AReleasedVerbRefusesOneExtraPositionalAndNamesIt(string command, string[] argv, int formMax)
    {
        // Only the widest form of a verb is held to the limit.
        if (formMax != CliPositionalArity.MaxFor(command) || formMax == CliPositionalArity.Unbounded) return;
        // The subject is itself the first positional, so a stray before it is a different verb.
        if (command == "query subject") return;
        var lead = LeadingWords(argv);
        // Strays go behind the command words and take the form one past its limit.
        var own = Positionals(argv) - 1;
        var strays = Enumerable.Repeat(Stray, formMax - own + 1);
        string[] withStray = [.. argv[..lead], .. strays, .. argv[lead..]];
        var exit = Run(withStray, out var error);
        Assert.NotEqual(0, exit);
        Assert.Contains("positional argument", error, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ReleasedForms))]
    public void AReleasedVerbStillTakesItsDocumentedPositionals(string command, string[] argv, int formMax)
    {
        Run(argv, out var error);
        Assert.False(error.Contains("positional argument", StringComparison.Ordinal), $"{command} (up to {formMax}): {string.Join(' ', argv)}: {error}");
    }

    [Fact]
    public void ParsimonyStatusIsItsOwnReadCommandThatTakesOnlyTheWordStatus()
    {
        var flags = new Dictionary<string, string> { ["project"] = "p", ["proposal"] = "x" };
        var name = CliCommandNames.Resolve("parsimony", flags, ["status"]);
        Assert.Equal("parsimony status", name);
        Assert.Equal(AgentClass.Read, CommandCatalog.All.Single(command => command.Name == name).Agent);
        Assert.Equal(1, CliPositionalArity.MaxFor(name));
    }
}
