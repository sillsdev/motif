using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Help;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class HelpCommandTests : HelpTestBase
{
    [Fact]
    public void QuerySubjectHelpNamesEveryRegisteredSubjectAndTheReadingsForm()
    {
        var registered = SIL.Motif.Contract.Query.Subjects.ReadSubjects.All.Select(subject => subject.Name).ToArray();
        var subject = Run("help", "query", "subject").Output;
        var list = Regex.Match(subject, "LibLCM object: (?<list>[^.]+)\\.").Groups["list"].Value;
        var named = list.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Where(word => word != "or").ToArray();
        Assert.Equal(registered.Order(StringComparer.Ordinal), named.Order(StringComparer.Ordinal));
        Assert.Contains("--in trial:<jobId>", subject, StringComparison.Ordinal);

        var group = Run("help", "query").Output;
        var summary = group.Split('\n').Single(text => text.StartsWith("query <subject> reads", StringComparison.Ordinal));
        Assert.All(registered, name => Assert.Contains(name, summary, StringComparison.Ordinal));
    }

    [Fact]
    public void QuerySubjectHelpNamesEveryColumnOfEverySubject()
    {
        var page = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SIL.Motif.Help", "Content", "en", "commands", "query-subject.md"));
        var missing = SIL.Motif.Contract.Query.Subjects.ReadSubjects.All
            .SelectMany(subject => subject.Columns.Select(column => (subject: subject.Name, column: column.Name)))
            .Where(item => !page.Contains("`" + item.column + "`", StringComparison.Ordinal)
                && !page.Contains("`+" + item.column + "`", StringComparison.Ordinal))
            .Select(item => item.subject + "." + item.column)
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void EveryHelpPageInTheExportIsItsSourceFile()
    {
        var result = Run("help", "--all", "--json");
        Assert.Equal(0, result.ExitCode);
        var contentRoot = Path.Combine(FindRepositoryRoot(), "src", "SIL.Motif.Help", "Content", "en");
        using var document = JsonDocument.Parse(result.Output);
        var differing = document.RootElement.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.TryGetProperty("helpPage", out var page) && page.ValueKind == JsonValueKind.String)
            .Select(entry => (kind: entry.GetProperty("kind").GetString()!, slug: entry.GetProperty("slug").GetString()!,
                page: NormalizeNewlines(entry.GetProperty("helpPage").GetString()!)))
            .Where(entry => !File.Exists(SourcePage(contentRoot, entry.kind, entry.slug))
                || NormalizeNewlines(File.ReadAllText(SourcePage(contentRoot, entry.kind, entry.slug))) != entry.page)
            .Select(entry => entry.kind + " " + entry.slug)
            .ToArray();

        Assert.Empty(differing);
    }

    private static string SourcePage(string contentRoot, string kind, string slug) => Path.Combine(contentRoot,
        kind switch { "command" => "commands", "term" => "terms", "guide" => "guide", _ => kind }, slug.Replace('/', Path.DirectorySeparatorChar) + ".md");

    [Fact]
    public void EveryCatalogFormAppearsOnItsVerbsHelp()
    {
        // A second form is catalogued as "<verb> --<flag>"; the verb's help lists it.
        var missing = CommandCatalog.CliCommands
            .Where(command => command.Cli!.UsageLines.Count > 0)
            .Select(command => (command, page: command.Name.Contains(" --", StringComparison.Ordinal)
                ? command.Name[..command.Name.IndexOf(" --", StringComparison.Ordinal)]
                : command.Name))
            .Where(item => CommandCatalog.Find(item.page) is not null)
            .SelectMany(item => item.command.Cli!.UsageLines
                .SelectMany(line => line.Split(" OR ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(line => (item.page, line)))
            .Where(item => item.line.StartsWith(item.page + " ", StringComparison.Ordinal))
            .Where(item => !Run(["help", .. item.page.Split(' ')]).Output.Contains(item.line, StringComparison.Ordinal))
            .Select(item => $"{item.page}: {item.line}")
            .ToArray();
        Assert.Empty(missing);
    }

    [Fact]
    public void WordformDisposeHelpListsTheFromFileForm()
    {
        var output = Run("help", "wordform", "dispose").Output;
        Assert.Contains("wordform dispose --from-file <path>", output, StringComparison.Ordinal);
        Assert.Contains("--dry-run", output, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryAutonomousVerbHelpMentionsTheAutonomousFlag()
    {
        var failures = CommandCatalog.CliCommands.Where(command => command.Surface == CommandSurface.Autonomous)
            .Select(command => command.Name)
            .Where(name => !Run(["help", .. name.Split(' '), "--autonomous"]).Output.Contains("--autonomous", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(failures);
    }

    [Fact]
    public void ACommandFollowedByAnArgumentIsNotShadowedByAShorterCommand()
    {
        var names = CatalogedCommandNames();
        var failures = names.Where(IsPlainMultiWord)
            .Select(code => (Code: code, Shorter: code[..code.LastIndexOf(' ')]))
            .Where(pair => names.Contains(pair.Shorter, StringComparer.Ordinal))
            .Where(pair => !HelpOpensWith(pair.Code, []) || !HelpOpensWith(pair.Shorter, ["notaword"]))
            .Select(pair => pair.Code)
            .ToArray();

        Assert.Empty(failures);
        Assert.Contains(names, name => IsPlainMultiWord(name) && names.Contains(name[..name.LastIndexOf(' ')], StringComparer.Ordinal));
    }

    [Fact]
    public void HelpForTheTrialListsVerbose()
    {
        var result = Run("help", "trial");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--verbose", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryVerbGroupInTheCatalogResolvesAsATopicListingItsVerbsWithGates()
    {
        Assert.Contains("guide", HelpCommand.VerbGroups.Keys);
        Assert.Contains("query", HelpCommand.VerbGroups.Keys);
        var catalog = HelpCatalog.Load();
        var failures = new System.Collections.Generic.List<string>();
        foreach (var (group, verbs) in HelpCommand.VerbGroups)
        {
            var result = Run(true, "help", group);
            Assert.DoesNotContain("No summary yet", result.Output, StringComparison.Ordinal);
            if (result.ExitCode != 0) { failures.Add($"{group}: exit {result.ExitCode}"); continue; }
            if (!result.Output.Contains($"motif help {group} <verb>", StringComparison.Ordinal))
                failures.Add($"{group}: no pointer to 'motif help {group} <verb>'");
            foreach (var verb in verbs)
            {
                var line = result.Output.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith(verb + " ", StringComparison.Ordinal));
                var surface = CommandCatalog.All.First(command => command.Name == verb).Surface;
                var gate = surface.ToString();
                if (line is null || !line.Contains($"[{gate}]", StringComparison.Ordinal))
                    failures.Add($"{group}: verb '{verb}' missing or without gate [{gate}]");
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void AVerbGroupTopicHasNoPlaceholderSummaryAndHidesDeveloperVerbsUntilEnabled()
    {
        var guide = Run(false, "help", "guide");
        Assert.Equal(0, guide.ExitCode);
        Assert.DoesNotContain("No summary yet", guide.Output, StringComparison.Ordinal);
        Assert.Matches(@"guide show\s+\[Released\]", guide.Output);
        Assert.Matches(@"guide edit\s+\[Released\]", guide.Output);
        Assert.Matches(@"guide decide\s+\[Released\]", guide.Output);
        Assert.Matches(@"guide check\s+\[Released\] \S", guide.Output);

        var released = Run(false, "help", "proposal");
        Assert.Equal(0, released.ExitCode);
        Assert.DoesNotContain("[Developer]", released.Output, StringComparison.Ordinal);
        Assert.Contains("[Developer]", Run(true, "help", "proposal").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void AVerbGroupTopicHasJsonAndIsListedInTheExport()
    {
        var result = Run(false, "help", "guide", "--json");
        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        Assert.Equal("guide", document.RootElement.GetProperty("group").GetString());
        var verb = document.RootElement.GetProperty("verbs").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == "guide show");
        Assert.Equal("Released", verb.GetProperty("gate").GetString());
        Assert.Equal("motif help guide show", verb.GetProperty("helpTopic").GetString());
        Assert.False(string.IsNullOrWhiteSpace(verb.GetProperty("summary").GetString()));

        using var export = JsonDocument.Parse(Run(false, "help", "--all", "--json").Output);
        Assert.Contains(export.RootElement.GetProperty("verbGroups").EnumerateArray(),
            item => item.GetProperty("group").GetString() == "guide");
    }

    [Fact]
    public void AVerbGroupThatIsAlsoATopicKeepsItsPageAndGainsAVerbsSection()
    {
        var result = Run(true, "help", "parsimony");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(HelpCatalog.Load().Find(HelpEntryKind.Command, "parsimony")!.Title, result.Output.Split('\n')[0].TrimEnd('\r'));
        Assert.Contains("Verbs:", result.Output, StringComparison.Ordinal);
        Assert.Contains("parsimony dispose", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpListsReleasedCommandsWithTitles()
    {
        var result = Run("help");

        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"^Motif \(tech demo\) (?:—|-) report problems at https://github\.com/sillsdev/motif/issues", result.Output);
        Assert.Contains("Open a project", result.Output, StringComparison.Ordinal);
        Assert.Contains("Measure a Selection", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Create a Draft", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposerHelpOpensWithTheEncodingGuideLine()
    {
        var line = HelpCatalog.Load().Find(HelpEntryKind.Command, "compose-author-phonological-rule")!.GuideLine;
        Assert.Contains("nasal-assimilation", line, StringComparison.Ordinal);

        foreach (var arguments in new[] { new[] { "help", "compose-author-phonological-rule" }, ["help", "compose-author-phonological-rule", "--full"] })
        {
            var result = Run(arguments);
            Assert.Equal(0, result.ExitCode);
            var lines = result.Output.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal(line, lines[1]);
            Assert.Equal(HelpCatalog.Load().Find(HelpEntryKind.Command, "compose-author-phonological-rule")!.Redirect, lines[2]);
        }
    }

    [Fact]
    public void HelpListsAndShowsTheEncodingGuides()
    {
        var list = Run("help");
        Assert.Equal(0, list.ExitCode);
        Assert.Contains("Encoding guides", list.Output, StringComparison.Ordinal);
        Assert.Contains("guide:encoding/nasal-assimilation", list.Output, StringComparison.Ordinal);

        var guide = Run("help", "guide:encoding/nasal-assimilation", "--full");
        Assert.Equal(0, guide.ExitCode);
        Assert.Contains("Segmental nasal assimilation", guide.Output, StringComparison.Ordinal);
        Assert.Contains(
            HelpCatalog.Load().GetHelpPage(HelpEntryKind.Guide, "encoding/nasal-assimilation")!.Split('\n')[0].TrimEnd('\r'),
            guide.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mechanism-ladder")]
    [InlineData("stem-names")]
    public void HelpListsAndShowsTheLadderAndStemNameGuides(string topic)
    {
        Assert.Contains("guide:encoding/" + topic, Run("help").Output, StringComparison.Ordinal);

        var guide = Run("help", "guide:encoding/" + topic, "--full");
        Assert.Equal(0, guide.ExitCode);
        Assert.Contains(
            HelpCatalog.Load().GetHelpPage(HelpEntryKind.Guide, "encoding/" + topic)!.Split('\n')[0].TrimEnd('\r'),
            guide.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpDiscoversAutonomousAndDeveloperCommandsWhenBothAreOff()
    {
        var result = Run("help");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Advanced AI", result.Output, StringComparison.Ordinal);
        Assert.Contains("Autonomous commands", result.Output, StringComparison.Ordinal);
        Assert.Contains("Developer commands", result.Output, StringComparison.Ordinal);
        Assert.Contains("MOTIF_DEVELOPER_COMMANDS=1", result.Output, StringComparison.Ordinal);
        Assert.Contains("pending-changes", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpDiscoveryListsCompleteCatalogNamesOnEachHiddenSurface()
    {
        var result = Run("help");

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split(Environment.NewLine);
        var autonomousHeader = Array.FindIndex(lines, line => line.StartsWith("Autonomous commands", StringComparison.Ordinal));
        var developerHeader = Array.FindIndex(lines, line => line.StartsWith("Developer commands", StringComparison.Ordinal));
        Assert.True(autonomousHeader >= 0 && developerHeader > autonomousHeader);

        var autonomousNames = lines[autonomousHeader + 1].Split("  ", StringSplitOptions.RemoveEmptyEntries);
        var developerNames = lines[developerHeader + 1].Split("  ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(CommandsForSurface(CommandSurface.Autonomous), autonomousNames);
        Assert.Equal(CommandsForSurface(CommandSurface.Developer), developerNames);

        var projectCreate = CommandCatalog.All.SingleOrDefault(command => command.Name == "project create");
        if (projectCreate is not null)
        {
            Assert.Equal(CommandSurface.Autonomous, projectCreate.Surface);
            Assert.Equal(AgentClass.Draft, projectCreate.Agent);
            Assert.False(projectCreate.IsAgentTool);
            Assert.DoesNotContain("project create", developerNames, StringComparer.Ordinal);
            var help = Run("help", "project", "create");
            Assert.Equal(0, help.ExitCode);
            Assert.Contains("MOTIF_AUTONOMOUS=1", help.Output, StringComparison.Ordinal);
            var full = Run("help", "project", "create", "--full");
            Assert.Equal(0, full.ExitCode);
            Assert.Contains("motif project create --into", full.Output, StringComparison.Ordinal);
            Assert.Contains("an empty grammar; FieldWorks' own new project has 23 phonemes", full.Output, StringComparison.Ordinal);
            Assert.Contains("subfolder named after `--name` inside `--into`", full.Output, StringComparison.Ordinal);
            Assert.Contains("Ordinary Unicode letters remain word-forming", full.Output, StringComparison.Ordinal);
            Assert.Contains("Initialize a project", full.Output, StringComparison.Ordinal);
            Assert.Contains("Capture a Baseline", full.Output, StringComparison.Ordinal);
            Assert.Contains("Add a Source", full.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void HelpDocumentsTheMcpEntryPoint()
    {
        var list = Run("help");
        Assert.Contains("Other entry points:", list.Output, StringComparison.Ordinal);
        Assert.Contains("mcp", list.Output, StringComparison.Ordinal);

        var mcp = Run("help", "mcp", "--full");
        Assert.Equal(0, mcp.ExitCode);
        Assert.Contains("Usage: motif mcp", mcp.Output, StringComparison.Ordinal);
        Assert.Contains("waiting for initialization", mcp.Output, StringComparison.Ordinal);
        Assert.Contains("Apply is never a tool", mcp.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Advanced AI", mcp.Output, StringComparison.Ordinal);
        Assert.Contains("A clean exit after standard input reaches EOF means the session ended", mcp.Output,
            StringComparison.Ordinal);
        Assert.Contains("by itself, it does not show that startup failed", mcp.Output, StringComparison.Ordinal);
        Assert.Contains("MCP launch log", mcp.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pending-changes", "MOTIF_DEVELOPER_COMMANDS=1", "")]
    public void HelpForAnUnavailableCommandExplainsItsEnablement(string command, string instruction, string pathHint)
    {
        var result = Run("help", command);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(command, result.Output, StringComparison.Ordinal);
        Assert.Contains(instruction, result.Output, StringComparison.Ordinal);
        if (pathHint.Length > 0)
            Assert.Contains(pathHint, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void HelpShowsAutonomousAndDeveloperCommandsWhenEnabled()
    {
        var result = Run(true, "help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Developer commands (enabled)", result.Output,
            StringComparison.Ordinal);
        Assert.Contains("Start a Proposal", result.Output, StringComparison.Ordinal);
        Assert.Contains("parsimony status", result.Output, StringComparison.Ordinal);
        Assert.Contains("store prune", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void CliHelpContainsNoUserVisibleBetaCopy()
    {
        var result = Run("help");
        Assert.Equal(0, result.ExitCode);
        Assert.False(Regex.IsMatch(result.Output, @"\bbeta\b", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void HelpForACommandPrintsItsTitleDescriptionUsageAndUrl()
    {
        var result = Run("help", "assess");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Measure a Selection", result.Output, StringComparison.Ordinal);
        Assert.Contains("PanGloss", result.Output, StringComparison.Ordinal);
        Assert.Contains("Usage: motif assess", result.Output, StringComparison.Ordinal);
        Assert.Contains("https://motif-docs.pages.dev/reference/commands/assess/", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void FullHelpPrintsTheHelpPageAndResolvesCommandLinks()
    {
        var result = Run("help", "assess", "--full");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("When to use", result.Output, StringComparison.Ordinal);
        Assert.Contains("motif help overview", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void FullHelpResolvesAQualifiedNestedGuide()
    {
        var result = Run("help", "guide:agents/start-here", "--full");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Using Motif from an agent", result.Output, StringComparison.Ordinal);
        Assert.Contains(
            "Expanded help: motif help guide:agents/start-here --full", result.Output, StringComparison.Ordinal);
        Assert.Contains("Call Motif as", result.Output, StringComparison.Ordinal);
        Assert.Contains("https://motif-docs.pages.dev/guide/agents/start-here/", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonHelpExportsAQualifiedGuideWithItsHierarchicalCodeAndFullPage()
    {
        var result = Run("help", "guide:learn/stems-and-the-lexicon", "--json");

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var entry = json.RootElement;

        Assert.Equal("guide", entry.GetProperty("kind").GetString());
        Assert.Equal("learn/stems-and-the-lexicon", entry.GetProperty("code").GetString());
        Assert.Equal("learn/stems-and-the-lexicon", entry.GetProperty("slug").GetString());
        Assert.Contains(
            "# Stems and the lexicon", entry.GetProperty("helpPage").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("/learn/stems-and-the-lexicon/", entry.GetProperty("url").GetString());
    }

    [Fact]
    public void GuideQualifierSelectsTheGuideWhenItsCodeMatchesAnotherEntry()
    {
        var result = Run("help", "guide:baseline", "--json");

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal("guide", json.RootElement.GetProperty("kind").GetString());
        Assert.Equal("baseline", json.RootElement.GetProperty("code").GetString());
        Assert.Equal("Baseline", json.RootElement.GetProperty("title").GetString());
        Assert.EndsWith("/guide/baseline/", json.RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public void FullHelpAcceptsACommandCodeThatContainsAFlagLikePart()
    {
        var result = Run("help", "apply", "--all-pending", "--full");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("When to use it", result.Output, StringComparison.Ordinal);
        Assert.Contains("What it prints", result.Output, StringComparison.Ordinal);
        Assert.Contains("motif help overview", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsimonyHelpShowsTheBaselineReportPathAndAssessmentInputBoundary()
    {
        var parsimony = Run("help", "parsimony", "--full");

        Assert.True(parsimony.ExitCode == 0, parsimony.Error);
        Assert.Contains("motif baseline capture --project \"<fwdata>\" --json", parsimony.Output,
            StringComparison.Ordinal);
        Assert.Contains("motif parsimony --project \"<fwdata>\" --measure P-adhoc-duplicate " +
            "--evidence-scope project-approved --wait --json", parsimony.Output, StringComparison.Ordinal);

        var report = Run("help", "report", "--full");
        Assert.Equal(0, report.ExitCode);
        Assert.Contains("Supplying that Assessment to", report.Output, StringComparison.Ordinal);
        Assert.Contains("report --kind parsimony", report.Output, StringComparison.Ordinal);

        var kinds = Run("help", "report", "--list-kinds", "--full");
        Assert.Equal(0, kinds.ExitCode);
        Assert.Contains("the Parsimony producer needs a frozen Baseline evidence bundle", kinds.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedHelpCallUsesTheInvocationErrorExitCode()
    {
        var result = Run("help", "--json");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Usage: motif help", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownHelpNameKeepsTheUnknownNameExitCode()
    {
        var result = Run("help", "not-a-released-command");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("No released command, glossary term, or Guide", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("trial")]
    public void JobWaitUsageIncludesTheWaitTimeoutOption(string command)
    {
        var descriptor = Assert.Single(CommandCatalog.CliCommands, item => item.Name == command);

        Assert.Contains("--wait-timeout-ms <ms>", Assert.Single(descriptor.Cli!.UsageLines), StringComparison.Ordinal);
    }

    [Fact]
    public void CompoundCommandUsageDoesNotRepeatTheExecutableName()
    {
        var result = Run("help", "jobs", "move");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage: motif jobs move", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage: motif motif", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonHelpEmitsOneCompleteCommandEntry()
    {
        var result = Run("help", "assess", "--json");

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var entry = json.RootElement;

        Assert.Equal("command", entry.GetProperty("kind").GetString());
        Assert.Equal("assess", entry.GetProperty("code").GetString());
        Assert.Equal("assess", entry.GetProperty("slug").GetString());
        Assert.Equal("Measure a Selection", entry.GetProperty("title").GetString());
        Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("description").GetString()));
        Assert.Contains("PanGloss", entry.GetProperty("helpPage").GetString(), StringComparison.Ordinal);
        Assert.NotEmpty(entry.GetProperty("usage").EnumerateArray());
        Assert.Equal("Released", entry.GetProperty("surface").GetString());
        Assert.EndsWith("/reference/commands/assess/", entry.GetProperty("url").GetString());
    }

    [Fact]
    public void AllJsonExportsEveryHelpEntryInTheSharedShape()
    {
        var result = Run("help", "--all", "--json");

        Assert.Equal(0, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal("en", root.GetProperty("locale").GetString());
        Assert.Equal("https://motif-docs.pages.dev", root.GetProperty("siteRoot").GetString());

        var entries = root.GetProperty("entries").EnumerateArray().ToArray();
        var commands = entries.Where(entry => entry.GetProperty("kind").GetString() == "command").ToArray();
        var guides = entries.Where(entry => entry.GetProperty("kind").GetString() == "guide").ToArray();
        Assert.Equal(
            CommandCatalog.All.Where(command => command.Surface is CommandSurface.Released or CommandSurface.Released)
                .Select(command => command.Name).Order(StringComparer.Ordinal),
            commands.Select(entry => entry.GetProperty("code").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(entries, entry =>
        {
            Assert.True(entry.TryGetProperty("kind", out _));
            Assert.True(entry.TryGetProperty("code", out _));
            Assert.True(entry.TryGetProperty("slug", out _));
            Assert.True(entry.TryGetProperty("title", out _));
            Assert.True(entry.TryGetProperty("description", out _));
            Assert.True(entry.TryGetProperty("helpPage", out _));
            Assert.True(entry.TryGetProperty("url", out _));
        });
        Assert.All(commands, entry =>
        {
            Assert.True(entry.TryGetProperty("usage", out _));
            var code = entry.GetProperty("code").GetString();
            Assert.Equal(CommandCatalog.All.Single(command => command.Name == code).Surface.ToString(),
                entry.GetProperty("surface").GetString());
        });
        var catalogGuides = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"))
            .Entries.Where(entry => entry.Kind == HelpEntryKind.Guide)
            .Select(entry => entry.Code).Order(StringComparer.Ordinal);
        Assert.Equal(catalogGuides, guides.Select(entry => entry.GetProperty("code").GetString()!)
            .Order(StringComparer.Ordinal));
        Assert.Contains(entries, entry => entry.GetProperty("kind").GetString() == "guide"
            && entry.GetProperty("code").GetString() == "agents/start-here"
            && entry.GetProperty("url").GetString() == "https://motif-docs.pages.dev/guide/agents/start-here/");
        Assert.Contains(entries, entry => entry.GetProperty("kind").GetString() == "guide"
            && entry.GetProperty("code").GetString() == "learn/index"
            && entry.GetProperty("url").GetString() == "https://motif-docs.pages.dev/learn/");
    }

    [Fact]
    public void HelpForThePhonologyExamplesParentTopicNamesEverySubcommand()
    {
        var subcommands = new[] { "save", "list", "show", "check", "results" };
        var brief = Run("help", "phonology-examples");
        var full = Run("help", "phonology-examples", "--full");

        Assert.Equal(0, brief.ExitCode);
        Assert.Equal(0, full.ExitCode);
        foreach (var subcommand in subcommands)
        {
            Assert.Contains(subcommand, brief.Output, StringComparison.Ordinal);
            Assert.Contains("phonology-examples " + subcommand, full.Output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReleasedCommandsAndOptionsMatchTheCommandList()
    {
        var directory = CommandsGolden.DirectoryPath(FindRepositoryRoot());
        var result = Run("help", "--all", "--json");
        Assert.True(result.ExitCode == 0, result.Error);
        using var help = JsonDocument.Parse(result.Output);
        var commands = help.RootElement.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.GetProperty("kind").GetString() == "command")
            .ToDictionary(entry => entry.GetProperty("code").GetString()!, entry => entry.GetProperty("usage")
                .EnumerateArray().Select(line => line.GetString()!.Replace("Usage: ", "", StringComparison.Ordinal)));
        Assert.Equal(CommandCatalog.All.Where(command => command.Surface == CommandSurface.Released)
            .Select(command => command.Name).Order(StringComparer.Ordinal), commands.Keys.Order(StringComparer.Ordinal));
        var actualLines = commands.OrderBy(command => command.Key, StringComparer.Ordinal)
            .Select(command => command.Key + ": " + string.Join(" OR ", command.Value)).ToArray();
        var actualByFile = CommandsGolden.Partition(actualLines);
        var expectedByFile = CommandsGolden.Sync(directory, actualByFile);

        var differences = new List<string>();
        foreach (var file in expectedByFile.Keys.Union(actualByFile.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var expectedFile = expectedByFile.GetValueOrDefault(file, []);
            var actualFile = actualByFile.GetValueOrDefault(file, []);
            differences.AddRange(expectedFile.Except(actualFile, StringComparer.Ordinal).Select(line => $"- [{file}] {line}"));
            differences.AddRange(actualFile.Except(expectedFile, StringComparer.Ordinal).Select(line => $"+ [{file}] {line}"));
        }

        Assert.True(differences.Count == 0, "Golden/commands/ is stale; after an intended change run this test with " +
            "MOTIF_UPDATE_GOLDEN=1 and commit the diff.\n" + string.Join("\n", differences));
        Assert.Equal(expectedByFile.Keys, actualByFile.Keys);
        foreach (var (file, expectedFile) in expectedByFile)
            Assert.Equal(expectedFile, actualByFile[file]);
    }

    [Fact]
    public void EveryHelpPageRendersAndNamesItsOptions()
    {
        var composerRoutes = SIL.Motif.Commands.ProposalCommands.ComposerDescriptors
            .Where(composer => composer.CliRoute is not null)
            .ToDictionary(composer => composer.Verb, composer => composer.CliRoute!, StringComparer.Ordinal);
        var pages = HelpCatalog.Load().Entries
            .Select(entry => entry.Kind == HelpEntryKind.Guide ? "guide:" + entry.Code : entry.Code)
            .Concat(CommandCatalog.All.Select(command => command.Name))
            .Distinct(StringComparer.Ordinal);
        var failures = new List<string>();

        foreach (var page in pages)
        {
            var result = Run(true, "help", page, "--full");
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
            {
                failures.Add($"{page}: exit {result.ExitCode} {result.Error}");
                continue;
            }
            // Only the usage lines count: a prose line may name a flag of another command.
            var command = CommandCatalog.Find(composerRoutes.GetValueOrDefault(page, page));
            var flags = command?.Cli?.UsageLines.Where(line => CliPositionalArity.IsUsageOf(command, line))
                .SelectMany(line => Regex.Matches(line, "(?<![\\w-])--([a-z][a-z0-9-]*)").Select(match => match.Groups[1].Value))
                .Distinct(StringComparer.Ordinal) ?? [];
            failures.AddRange(flags
                .Where(flag => !Regex.IsMatch(result.Output, "--" + flag + "(?![a-z0-9-])"))
                .Select(flag => $"{page}: does not name --{flag}"));
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void AssessHelpNeverOffersAStoredReadOptionWithoutTheAssessmentItReads()
    {
        var page = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SIL.Motif.Help", "Content", "en",
            "commands", "assess.md"));

        // `motif query words` has an --out of its own.
        var own = Regex.Replace(page.ReplaceLineEndings("\n"), "`motif query [^`]*`", "");
        var alone = own.Split("\n\n")
            .Where(paragraph => Regex.IsMatch(paragraph, "--(cursor|out|force)(?![a-z0-9-])"))
            .Where(paragraph => !paragraph.Contains("--assessment", StringComparison.Ordinal))
            .ToArray();

        Assert.Contains("--assessment <id>", page, StringComparison.Ordinal);
        Assert.True(alone.Length == 0, string.Join("\n\n", alone));
    }

    [Fact]
    public void HelpAllListsEntriesByKindThenOrdinalCode()
    {
        var result = Run("help", "--all", "--json");
        using var document = JsonDocument.Parse(result.Output);
        var entries = document.RootElement.GetProperty("entries").EnumerateArray()
            .Select(entry => (Kind: entry.GetProperty("kind").GetString()!, Code: entry.GetProperty("code").GetString()!)).ToList();
        string[] kinds = ["command", "term", "guide"];

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            entries.OrderBy(entry => Array.IndexOf(kinds, entry.Kind)).ThenBy(entry => entry.Code, StringComparer.Ordinal),
            entries);
        Assert.DoesNotContain(entries, entry => Array.IndexOf(kinds, entry.Kind) < 0);
    }

    [Fact]
    public void HelpListsEveryCommandWithAUsageLine()
    {
        var result = Run("help", "--all", "--json");

        Assert.True(result.ExitCode == 0, result.Error);
        using var help = JsonDocument.Parse(result.Output);
        var commands = help.RootElement.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.GetProperty("kind").GetString() == "command")
            .ToDictionary(entry => entry.GetProperty("code").GetString()!, StringComparer.Ordinal);
        foreach (var name in new[] { "parsimony --dry-run --wait" })
            Assert.Contains("--wait", commands[name].GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("assess")]
    [InlineData("dry-run")]
    [InlineData("trial")]
    [InlineData("baseline", "capture")]
    [InlineData("compose-author-lexical-entry")]
    public void AVerbFollowedByHelpFlagPrintsTheSameHelpAndExitsZero(params string[] verb)
    {
        var viaFlag = Run(true, [.. verb, "--help"]);
        var viaHelp = Run(true, ["help", .. verb]);

        Assert.Equal(0, viaFlag.ExitCode);
        Assert.Equal(0, viaHelp.ExitCode);
        Assert.Equal(viaHelp.Output, viaFlag.Output);
        Assert.NotEmpty(viaFlag.Output);
    }

    [Fact]
    public void TheHelpFlagAfterOtherFlagsStillFindsTheVerb()
    {
        var viaFlag = Run(true, "trial", "--project", "x.fwdata", "--help");

        Assert.Equal(0, viaFlag.ExitCode);
        Assert.Equal(Run(true, "help", "trial").Output, viaFlag.Output);
    }

    [Fact]
    public void TheBareHelpFlagListsTheCommandsAndExitsZero()
    {
        var result = Run("--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Run("help").Output, result.Output);
    }

    [Fact]
    public void HelpForATopicWithoutACommandPrintsThePageAndExitsZero()
    {
        var catalog = HelpCatalog.Load();
        var commandNames = CommandCatalog.All.Select(command => command.Name).ToHashSet(StringComparer.Ordinal);
        var topics = catalog.Entries
            .Where(entry => entry.Kind == HelpEntryKind.Command && !commandNames.Contains(entry.Code))
            .Select(entry => entry.Code)
            .ToArray();
        Assert.Contains("lexicon-import", topics);

        var failures = topics
            .SelectMany(topic => new[] { new[] { "help", topic }, ["help", topic, "--full"], ["help", topic, "--json"] })
            .Where(arguments => Run(true, arguments).ExitCode != 0)
            .Select(arguments => string.Join(' ', arguments))
            .ToArray();

        Assert.Empty(failures);
    }

    [Fact]
    public void ComposeHelpTellsWhereTheIntentSchemaAndTheCitationLimitAre()
    {
        var result = Run(true, "compose-author-lexical-entry", "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--intent", result.Output, StringComparison.Ordinal);
        Assert.Contains("find-composer", result.Output, StringComparison.Ordinal);
        Assert.Contains("--full", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryHelpPageThatNamesTheCitationLocatorStatesItsLimit()
    {
        var root = Path.Combine(FindRepositoryRoot(), "src", "SIL.Motif.Help", "Content", "en", "commands");
        var missing = Directory.GetFiles(root, "*.md")
            .Where(file => File.ReadAllText(file).Contains("--cite-locator", StringComparison.Ordinal))
            .Where(file => !File.ReadAllText(file).Contains("at most 300 characters", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToArray();

        Assert.Empty(missing);
    }

    [Fact]
    public void ProjectTagHelpMentionsTenCharacterCap()
    {
        var cliHelp = Run("project", "tag", "--help");
        Assert.Equal(0, cliHelp.ExitCode);
        Assert.Contains("at most 10 characters", cliHelp.Output, StringComparison.Ordinal);

        var fullHelp = Run("help", "project", "tag", "--full");
        Assert.Equal(0, fullHelp.ExitCode);
        Assert.Contains("at most 10 characters", fullHelp.Output, StringComparison.Ordinal);

        var setHelp = Run("help", "project tag --set");
        Assert.Equal(0, setHelp.ExitCode);
        Assert.Contains("at most 10 characters", setHelp.Output, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "plugin", "skills"))) return directory.FullName;
        throw new DirectoryNotFoundException("Could not find the repository root from the test output directory.");
    }

    private static string[] CommandsForSurface(CommandSurface surface) => CommandCatalog.CliCommands
        .Where(command => command.Surface == surface)
        .Select(command => command.Name)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static string NormalizeNewlines(string value) => value.Replace("\r\n", "\n", StringComparison.Ordinal);
}
