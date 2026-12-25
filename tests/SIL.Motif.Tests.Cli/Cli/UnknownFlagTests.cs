using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class UnknownFlagTests : IDisposable
{
    private const string Bogus = "zz-bogus-flag";
    private readonly string _root = MachineScope.UniqueScratch("motif-unknown-flag-");

    public UnknownFlagTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>Every command in commands.json that has a CLI invocation: a command name is the verb words, optionally followed by its own flag.</summary>
    public static IEnumerable<object[]> Verbs()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        var path = Path.Combine(repositoryRoot, "src", "SIL.Motif.Help", "Content", "en", "commands.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var name in document.RootElement.EnumerateObject().Select(property => property.Name)
                     .Where(name => CommandCatalog.All.Any(command => command.Name == name)))
            yield return [name];
    }

    [Theory]
    [MemberData(nameof(Verbs))]
    public void EveryCatalogVerbRefusesAnUnknownFlagWithItsUsageLine(string commandName)
    {
        // `query subject` names a real subject; two verbs take a record id.
        var words = commandName.Split(' ').Concat(commandName is "parsimony revise" or "parsimony retract" ? ["x"] : []).Select(word => commandName == "query subject" && word == "subject"
            ? ReadSubjects.All.First().Name : word);
        var argv = words.Concat(["--" + Bogus, "--json"]).ToArray();
        var result = CliInProcess.Run(_root, null, true, argv);
        if (result.Error.Contains("command.autonomous-required", StringComparison.Ordinal))
            result = CliInProcess.Run(_root, null, true, [.. argv, "--autonomous"]);

        // A catalog command with no CLI route of its own (reached through another verb) answers "Unknown command".
        if (result.Error.Contains("Unknown command", StringComparison.Ordinal)) return;
        Assert.True(result.Error.Contains(HostRefusalCodes.CliUnknownFlag, StringComparison.Ordinal),
            $"motif {commandName} --{Bogus}: exit {result.ExitCode}, stdout '{result.Output}', stderr '{result.Error}'");
        using var envelope = JsonDocument.Parse(result.Error[result.Error.IndexOf('{')..]);
        Assert.Equal(HostRefusalCodes.CliUnknownFlag, envelope.RootElement.GetProperty("code").GetString());
        Assert.StartsWith("Usage: motif ", envelope.RootElement.GetProperty("next").GetString(), StringComparison.Ordinal);
        Assert.Empty(result.Output);
    }

    [Fact]
    public async Task ANearMissSuggestsTheDeclaredFlag()
    {
        var result = await CliInProcess.RunAsync(_root, null, true, "guide", "list", "--projet", "x");

        Assert.Contains("has no flag --projet", result.Error, StringComparison.Ordinal);
        Assert.Contains("Did you mean --project?", result.Error, StringComparison.Ordinal);
        Assert.Contains("Usage: motif guide list --project", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AFarMissGivesNoSuggestion()
    {
        var result = CliInProcess.Run(_root, null, true, "guide", "list", "--guide", "GDR-1");

        Assert.Contains("has no flag --guide", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Did you mean", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFlagWrittenWithAnEqualsSignIsToldToUseTwoWords()
    {
        var result = await CliInProcess.RunAsync(_root, null, true, "guide", "list", "--limit=5", "--json");

        Assert.Contains("Write --limit 5, not --limit=5.", result.Error, StringComparison.Ordinal);
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("has no flag", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyGivenAnExpectFlagPointsToTheTrial()
    {
        var result = CliInProcess.Run(_root, null, true, "apply", "--proposal", "p", "--expect-loss", "f.txt", "--json");

        Assert.Contains("Declare --expect-loss on the Trial", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("explain", "--limit")]
    [InlineData("source", "--filter")]
    [InlineData("source", "--message")]
    public void AFlagTheCodeReadsIsNotRefusedAsUnknown(string verb, string flag)
    {
        var argv = verb == "source" ? new[] { "source", "add", flag, "x", "--json" } : [verb, flag, "x", "--json"];
        var result = CliInProcess.Run(_root, null, true, argv);

        Assert.DoesNotContain(HostRefusalCodes.CliUnknownFlag, result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("project", "project", 0)]
    [InlineData("projet", "project", 1)]
    [InlineData("prject", "projects", 2)]
    [InlineData("guide", "project", 6)]
    public void EditDistanceCountsSingleCharacterEdits(string a, string b, int expected) =>
        Assert.Equal(expected, CliFlagCheck.Distance(a, b));

    [Theory]
    [InlineData("show", "--6QnBvwSHCz9wDRM0u-gA")]
    [InlineData("wait", "--6QnBvwSHCz9wDRM0u-gA")]
    [InlineData("show", "-aQnBvwSHCz9wDRM0u-gAA")]
    [InlineData("wait", "-aQnBvwSHCz9wDRM0u-gAA")]
    public void JobsAcceptsACanonicalIdStartingWithDashesAsAPositional(string subverb, string jobId)
    {
        var result = CliInProcess.Run(_root, null, true, "jobs", subverb, jobId, "--project", Path.Combine(_root, "p.fwdata"), "--json");

        Assert.DoesNotContain(HostRefusalCodes.CliUnknownFlag, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("takes at most", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ARealFlagOfCanonicalIdLengthIsStillCheckedAsAFlag()
    {
        var onWrongVerb = CliInProcess.Run(_root, null, true, "jobs", "wait", "--include-linked-files", "--project", "x", "--json");
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, onWrongVerb.Error, StringComparison.Ordinal);

        var mistyped = CliInProcess.Run(_root, null, true, "jobs", "wait", "--wait-timout-ms", "100", "--project", "x", "--json");
        Assert.Contains(HostRefusalCodes.CliUnknownFlag, mistyped.Error, StringComparison.Ordinal);
        Assert.Contains("Did you mean --wait-timeout-ms?", mistyped.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("project", "export", "--include-linked-filez", "--include-linked-files")]
    [InlineData("apply", "", "--lock-wait-timeuot-ms", "--lock-wait-timeout-ms")]
    [InlineData("proposal", "trial", "--expect-declared-setz", "--expect-declared-sets")]
    public void AMistypedTwentyTwoCharFlagIsStillRefusedAsUnknownWithSuggestion(
        string verb, string subverb, string mistyped, string expected)
    {
        var argv = subverb.Length == 0
            ? new[] { verb, mistyped, "--project", "x", "--json" }
            : new[] { verb, subverb, mistyped, "--project", "x", "--json" };
        var result = CliInProcess.Run(_root, null, true, argv);

        Assert.Contains(HostRefusalCodes.CliUnknownFlag, result.Error, StringComparison.Ordinal);
        Assert.Contains($"Did you mean {expected}?", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectFlagCheckAcceptsABareCanonicalIdAndStillRefusesAKnownFlagName()
    {
        Assert.Null(CliFlagCheck.Unknown("jobs wait", ["6QnBvwSHCz9wDRM0u-gA"]));
        Assert.NotNull(CliFlagCheck.Unknown("jobs wait", ["include-linked-files"]));
    }
}
