using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class CliCommandNamesTests
{
    [Theory]
    [InlineData("add", "proposal comment add")]
    [InlineData("edit", "proposal comment edit")]
    [InlineData("delete", "proposal comment delete")]
    public void ACommentVerbResolvesToItsCatalogCommandSoTheSurfaceGateApplies(string action, string expected)
    {
        var name = CliCommandNames.Resolve("proposal", new Dictionary<string, string>(), ["comment", action, "p/one"]);

        Assert.Equal(expected, name);
        Assert.Contains(CommandCatalog.All, command => command.Name == name);
    }

    [Theory]
    [InlineData("guide", new[] { "source", "add" }, new string[0], "guide source add")]
    [InlineData("parsimony", new[] { "negative", "confirm" }, new string[0], "parsimony negative confirm")]
    [InlineData("backlog", new[] { "label", "define", "lbl" }, new string[0], "backlog label define")]
    [InlineData("import", new[] { "lexicon-document" }, new string[0], "import lexicon-document")]
    [InlineData("apply", new string[0], new[] { "all-pending=true" }, "apply --all-pending")]
    [InlineData("apply", new string[0], new[] { "proposal=p/1" }, "apply --proposal")]
    [InlineData("parsimony", new string[0], new[] { "dry-run=j1" }, "parsimony --dry-run")]
    [InlineData("parsimony", new string[0], new[] { "dry-run=j1", "wait=true" }, "parsimony --dry-run --wait")]
    [InlineData("parsimony", new string[0], new[] { "measure=all", "wait=true" }, "parsimony --measure all --wait")]
    [InlineData("current", new[] { "set", "src" }, new[] { "clear=true" }, "current set --clear")]
    [InlineData("project", new[] { "tag" }, new[] { "set=t" }, "project tag --set")]
    [InlineData("wordform", new[] { "dispose" }, new[] { "from-file=f.tsv" }, "wordform dispose --from-file")]
    [InlineData("report", new string[0], new[] { "list-kinds=true" }, "report --list-kinds")]
    [InlineData("trial", new string[0], new[] { "pending=true", "wait=true" }, "trial --pending")]
    public void MultiWordAndFlagVariantsResolveFromTheCatalog(
        string verb, string[] positionals, string[] flagPairs, string expected)
    {
        var flags = flagPairs.Select(pair => pair.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts[1]);

        var resolved = CliCommandNames.Resolve(verb, flags, positionals);

        Assert.Equal(expected, resolved);
        Assert.NotNull(CommandCatalog.Find(resolved));
    }

    [Fact]
    public void SubjectQueryFlagsComeFromTheUnifiedCatalog()
    {
        var declared = CliFlagCheck.DeclaredFlags("query subject");
        Assert.NotNull(declared);
        Assert.Contains("where", declared);
        Assert.Contains("select", declared);
        Assert.Contains("batch", declared);
        Assert.Contains("schema", declared);
        Assert.Contains("json", declared);
    }
}
