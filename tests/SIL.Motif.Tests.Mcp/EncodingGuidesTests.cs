using System.IO.Pipelines;
using System.Text.RegularExpressions;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Help;
using SIL.Motif.Commands;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class EncodingGuidesTests
{
    [Fact]
    public void EveryGuideIsEmbeddedAndListedAsAResource()
    {
        var result = EncodingGuides.ListResources();
        var resources = result.Resources
            .Where(resource => resource.Uri.StartsWith(EncodingGuides.UriPrefix, StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(EncodingGuides.Topics, resources.Select(resource => resource.Name));
        Assert.All(resources, resource =>
        {
            Assert.Equal("text/markdown", resource.MimeType);
            var contents = Assert.IsType<TextResourceContents>(
                Assert.Single(EncodingGuides.ReadResource(resource.Uri).Contents));
            Assert.Equal(resource.Uri, contents.Uri);
            Assert.Equal("text/markdown", contents.MimeType);
            Assert.Equal(EncodingGuides.ReadTopic(resource.Name), contents.Text);
            Assert.StartsWith("# ", contents.Text);
        });
    }

    [Fact]
    public void ComposerToolDescriptionsCarryTheGuideLineAfterTheTitle()
    {
        var help = HelpCatalog.Load();
        var verbs = ProposalCommands.ComposerDescriptors.Select(composer => composer.Verb)
            .Where(verb => help.Find(HelpEntryKind.Command, verb)?.Guides is not null).ToArray();
        Assert.NotEmpty(verbs);
        foreach (var verb in verbs)
        {
            var entry = help.Find(HelpEntryKind.Command, verb)!;
            Assert.StartsWith(entry.Title + ". " + entry.McpCallout + " " + entry.Description,
                ComposerTools.Describe(verb), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryMcpGuideIsTheSameTextAsTheCliHelpGuide()
    {
        var help = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        foreach (var topic in EncodingGuides.Topics.Where(topic => topic != "parsimony-references"))
            Assert.Equal(
                help.GetHelpPage(HelpEntryKind.Guide, "encoding/" + topic)!.ReplaceLineEndings("\n"),
                EncodingGuides.ReadTopic(topic));
    }

    [Fact]
    public void EveryGuideNamedByACommandExistsInEncodingGuides()
    {
        var help = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var missing = help.Entries
            .Where(entry => entry.Kind == HelpEntryKind.Command && entry.Guides is not null)
            .SelectMany(entry => entry.Guides!.Select(topic => $"{entry.Code}: {topic}"))
            .Where(item => !EncodingGuides.Topics.Contains(item.Split(": ", 2)[1], StringComparer.Ordinal))
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void EveryCatalogRecipeIsListedAndReadFromTheSharedHelpPage()
    {
        var recipes = ParsimonyRecipeCatalog.Load().Recipes;
        var resources = EncodingGuides.ListResources().Resources;
        var help = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        Assert.Equal(MeasureCatalog.All.Count, recipes.Count);

        foreach (var recipe in recipes)
        {
            var uri = "motif://parsimony/recipes/" + recipe.MeasureId;
            Assert.Contains(resources, resource => resource.Uri == uri);

            var content = Assert.IsType<TextResourceContents>(
                Assert.Single(EncodingGuides.ReadResource(uri).Contents));
            Assert.Equal(recipe.Page, content.Text);
            Assert.Equal(recipe.Page,
                help.GetHelpPage(HelpEntryKind.Guide, $"parsimony/recipes/{recipe.MeasureId.ToLowerInvariant()}"));
        }
    }

    [Fact]
    public async Task McpClientReadsARecipeFromTheSharedHelpCatalog()
    {
        const string measureId = "P-adhoc-duplicate";
        var recipe = ParsimonyRecipeCatalog.Load().Find(measureId)!;
        var uri = EncodingGuides.ParsimonyRecipeUriPrefix + measureId;
        var toServer = new Pipe();
        var fromServer = new Pipe();
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() => MotifMcpServer.RunAsync(
            new McpLaunchOptions(),
            toServer.Reader.AsStream(), fromServer.Writer.AsStream(), TextWriter.Null, stop.Token));
        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), fromServer.Reader.AsStream()));

        try
        {
            var resources = await client.ListResourcesAsync();
            Assert.Contains(resources, resource => resource.Uri == uri);
            var result = await client.ReadResourceAsync(uri);
            var content = Assert.IsType<TextResourceContents>(Assert.Single(result.Contents));
            Assert.Equal(recipe.Page, content.Text);
        }
        finally
        {
            await client.DisposeAsync();
            stop.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException) { }
        }
    }

    [Fact]
    public async Task TheReadToolReturnsEveryListedGuide()
    {
        var context = new ServerContext("unused.fwdata", "1.0",
            new NoRunnerLauncher(new JobRunnerLaunchOptions("root", null)), new ActivityLog(),
            ToolProfile.Builtin, TextWriter.Null);
        var tools = MotifMcpServer.Expose(ToolProfile.Builtin);
        Assert.Contains(tools, tool => tool.Name == "motif_guide");

        foreach (var topic in EncodingGuides.Topics)
        {
            var arguments = new Dictionary<string, JsonElement>
            {
                ["topic"] = JsonSerializer.SerializeToElement(topic),
            };
            var result = await MotifMcpServer.CallAsync(context, tools, "motif_guide", arguments, CancellationToken.None);

            Assert.False(result.IsError == true);
            var value = result.StructuredContent!.Value.GetProperty("result");
            Assert.Equal(topic, value.GetProperty("topic").GetString());
            Assert.Equal(EncodingGuides.UriPrefix + topic, value.GetProperty("uri").GetString());
            Assert.Equal(EncodingGuides.ReadTopic(topic), value.GetProperty("guide").GetString());
        }
    }

    // A quotation or line range that Black's file does not bear out is a wrong citation.
    [Theory]
    [InlineData("mechanism-ladder")]
    [InlineData("stem-names")]
    public void ABlackGuideQuotesAndCitesHisTextAsWritten(string topic)
    {
        Assert.Contains(topic, EncodingGuides.Topics);
        var lines = File.ReadAllLines(Path.Combine(FindRepoRoot(),
            "docs", "parser-help", "workflow", "sources", "black-flex-conceptual-intro-fulltext.txt"));
        var source = Normalize(string.Join(' ', lines));
        var guide = EncodingGuides.ReadTopic(topic);

        var quotes = Regex.Matches(guide, "\"([^\"]{20,})\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.NotEmpty(quotes);
        foreach (var quote in quotes)
            Assert.Contains(Normalize(quote), source, StringComparison.Ordinal);

        var ranges = Regex.Matches(guide, @"lines? (\d+)(?:-(\d+))?").ToArray();
        Assert.NotEmpty(ranges);
        foreach (var range in ranges)
        {
            var first = int.Parse(range.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var last = range.Groups[2].Success
                ? int.Parse(range.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : first;
            Assert.InRange(first, 1, last);
            Assert.True(last <= lines.Length, $"'{range.Value}' is past the end of Black's text.");
        }
    }

    [Fact]
    public void TheLadderListsSixRungsAndTheTwoPagesLinkEachOther()
    {
        var ladder = EncodingGuides.ReadTopic("mechanism-ladder");

        for (var rung = 1; rung <= 6; rung++)
            Assert.Contains($"\n{rung}. **", ladder, StringComparison.Ordinal);
        Assert.Contains("(guide:encoding/stem-names)", ladder, StringComparison.Ordinal);
        Assert.Contains("(guide:encoding/mechanism-ladder)", EncodingGuides.ReadTopic("stem-names"), StringComparison.Ordinal);
    }

    private static string Normalize(string text) =>
        Regex.Replace(text.Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u2019', '\'')
            .Replace("- ", "-"), @"\s+", " ").Trim().ToLowerInvariant();

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Could not find Motif.sln.");
    }

    [Fact]
    public void TheWorkflowNamesOnlyToolsThatExist()
    {
        var workflow = EncodingGuides.ReadTopic("workflow");
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
            workflow, @"motif_[a-z_]+"))
            Assert.Contains(match.Value, AgentTools.Names);
        Assert.DoesNotContain("motif_finish_proposal", workflow);
    }

    [Fact]
    public void ServerInstructionsFitTheStandaloneBudget()
    {
        var firstParagraph = DefaultInstructions.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0];

        Assert.InRange(firstParagraph.Length, 1, 512);
        Assert.Contains("do not invent affixes, allomorphs or example words", firstParagraph, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsimonyReferencesAreAvailableThroughTheSharedGuideResource()
    {
        Assert.Contains("parsimony-references", EncodingGuides.Topics);
        var guide = EncodingGuides.ReadTopic("parsimony-references");

        Assert.StartsWith("# Parsimony references\n", guide);
        Assert.Contains("**black-2018**", guide, StringComparison.Ordinal);
        Assert.Contains("**wexler-1993**", guide, StringComparison.Ordinal);
        Assert.Contains("**wexler-manzini-1987**", guide, StringComparison.Ordinal);
    }
}
