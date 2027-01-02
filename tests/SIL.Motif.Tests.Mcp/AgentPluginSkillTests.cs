using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using SIL.Motif.Mcp;
using Xunit;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class AgentPluginSkillTests
{
    private static readonly Regex ToolName = new(@"\bmotif_[a-z][a-z0-9_]*\b", RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownLink = new(@"!?\[[^\]]*\]\(([^)]+)\)", RegexOptions.CultureInvariant);
    // A `motif <verb>` call; `run: motif ...` is stored Guide text and `motif mcp` the client's server launch.
    private static readonly Regex CliInvocation = new(@"(?<!run: )\bmotif (?!mcp\b)[a-z][a-z-]*", RegexOptions.CultureInvariant);
    // Skills not yet converted to MCP calls; remove a name when converted, add none.
    private static readonly string[] SkillsStillShowingCliSteps = ["motif-workflow", "parsimony-review"];
    private static readonly string[] SkillNames =
    [
        "fieldworks-expert",
        "fieldworks-parsing-expert",
        "grammar",
        "grammar-discovery-loop",
        "linguistic-consultant",
        "motif-workflow",
        "parsimony-review",
        "rule-hypothesis-test",
    ];

    [Fact]
    public void PluginSkillsUseDiscoverableLayoutAndOnlyNameAvailableTools()
    {
        var repository = FindRepositoryRoot();
        var skillsRoot = Path.Combine(repository, "plugin", "skills");
        var skillFiles = Directory.GetFiles(skillsRoot, "*", SearchOption.AllDirectories)
            .Where(path => !Directory.Exists(path))
            .ToArray();
        var folders = Directory.GetDirectories(skillsRoot).ToDictionary(folder => Path.GetFileName(folder), StringComparer.Ordinal);

        Assert.Equal(SkillNames.Order(StringComparer.Ordinal), folders.Keys.Order(StringComparer.Ordinal));
        foreach (var name in SkillNames)
            Assert.True(File.Exists(Path.Combine(folders[name], "SKILL.md")), $"{name} must contain SKILL.md.");

        var knownTools = AgentTools.Names;
        foreach (var file in skillFiles)
        {
            var content = File.ReadAllText(file);
            var names = ToolName.Matches(content).Select(match => match.Value).Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            {
                Assert.Contains(name, knownTools);
                Assert.True(IsToolSkill(skillsRoot, file), $"Only the grammar, workflow, review, discovery-loop and rule-hypothesis skills may name tools: {file}");
            }
        }
    }

    [Fact]
    public void ShippedSkillsShowNoCliInvocationOutsideTheUnconvertedAllowlist()
    {
        var skillsRoot = Path.Combine(FindRepositoryRoot(), "plugin", "skills");
        var offenders = Directory.GetFiles(skillsRoot, "*.md", SearchOption.AllDirectories)
            .Where(file => !SkillsStillShowingCliSteps.Contains(
                Path.GetRelativePath(skillsRoot, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0],
                StringComparer.Ordinal))
            .SelectMany(file => CliInvocation.Matches(File.ReadAllText(file))
                .Select(match => $"{Path.GetRelativePath(skillsRoot, file)}: {match.Value}"))
            .ToArray();

        Assert.True(offenders.Length == 0,
            "Skills reach Motif through MCP; the CLI is a person's tool (Help page agents/start-here). Replace with the MCP tool, " +
            "or say the person does it in Motif: " + string.Join("; ", offenders));
    }

    [Fact]
    public void ToolCallExamplesInConvertedSkillsUseOnlyArgumentsTheToolSchemaDeclares()
    {
        var skillsRoot = Path.Combine(FindRepositoryRoot(), "plugin", "skills");
        var schemas = AgentTools.All.ToDictionary(tool => tool.Name, tool => tool.InputSchema, StringComparer.Ordinal);
        var checkedCalls = 0;
        var problems = new List<string>();
        foreach (var name in new[] { "grammar", "grammar-discovery-loop", "rule-hypothesis-test" })
        foreach (var file in Directory.GetFiles(Path.Combine(skillsRoot, name), "*.md", SearchOption.AllDirectories))
            foreach (var (tool, arguments) in CallExamples(File.ReadAllText(file)))
            {
                checkedCalls++;
                var where = $"{Path.GetRelativePath(skillsRoot, file)}: {tool}";
                if (!schemas.TryGetValue(tool, out var schema)) { problems.Add($"{where} is not a tool"); continue; }
                var declared = (schema["properties"] as JsonObject)?.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal) ?? [];
                problems.AddRange(arguments.Where(argument => !declared.Contains(argument))
                    .Select(argument => $"{where} has no argument '{argument}'"));
            }

        Assert.True(checkedCalls > 20, $"Expected the skills to hold call examples; found {checkedCalls}.");
        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }

    // Reads each `motif_tool(arg: value, ...)` example and yields the top-level argument names.
    private static IEnumerable<(string Tool, List<string> Arguments)> CallExamples(string text)
    {
        foreach (Match start in Regex.Matches(text, @"\b(motif_[a-z][a-z0-9_]*)\(", RegexOptions.CultureInvariant))
        {
            var arguments = new List<string>();
            var depth = 0;
            var expectName = true;
            char quote = '\0';
            for (var i = start.Index + start.Length; i < text.Length; i++)
            {
                var c = text[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') { quote = c; expectName = false; continue; }
                if (c is '(' or '[' or '{') { depth++; continue; }
                if (c is ']' or '}') { depth--; continue; }
                if (c == ')') { if (depth == 0) break; depth--; continue; }
                if (depth > 0) continue;
                if (c == ',') { expectName = true; continue; }
                if (expectName && (char.IsLetter(c) || c == '_'))
                {
                    var end = i;
                    while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
                    if (end < text.Length && text[end] == ':') arguments.Add(text[i..end]);
                    expectName = false;
                    i = end - 1;
                }
                else if (!char.IsWhiteSpace(c)) expectName = false;
            }
            yield return (start.Groups[1].Value, arguments);
        }
    }

    [Fact]
    public void TheCliAllowlistNamesOnlySkillsThatStillShowCliSteps()
    {
        var skillsRoot = Path.Combine(FindRepositoryRoot(), "plugin", "skills");
        foreach (var name in SkillsStillShowingCliSteps)
            Assert.Contains(Directory.GetFiles(Path.Combine(skillsRoot, name), "*.md", SearchOption.AllDirectories),
                file => CliInvocation.IsMatch(File.ReadAllText(file)));
    }

    [Fact]
    public void ConvertedToolSkillsPointToTheCliRuleOnce()
    {
        var skillsRoot = Path.Combine(FindRepositoryRoot(), "plugin", "skills");
        foreach (var name in new[] { "grammar", "grammar-discovery-loop", "rule-hypothesis-test" })
        {
            var text = File.ReadAllText(Path.Combine(skillsRoot, name, "SKILL.md"));
            Assert.Contains("`agents/start-here`", text, StringComparison.Ordinal);
            Assert.DoesNotContain("act on my behalf", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BothMcpConfigurationsRegisterOnlyTheMotifMcpServerWithNoShellPermission()
    {
        var plugin = Path.Combine(FindRepositoryRoot(), "plugin");
        foreach (var file in new[] { "mcp.json", ".mcp.json" })
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(plugin, file)))!.AsObject();
            var servers = root["mcpServers"]!.AsObject();
            var server = Assert.Single(servers);
            Assert.Equal("motif", server.Key);
            Assert.Equal("mcp", Assert.Single(server.Value!["args"]!.AsArray())!.GetValue<string>());
            Assert.DoesNotContain(root.Select(pair => pair.Key), key =>
                key.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("allow", StringComparison.OrdinalIgnoreCase));
        }
        Assert.False(File.Exists(Path.Combine(plugin, "settings.json")));
    }

    [Fact]
    public void TheCliIsAPersonsToolRuleIsWrittenOnceAndLinkedFromTheClientGuidance()
    {
        var repository = FindRepositoryRoot();
        var help = Path.Combine(repository, "src", "SIL.Motif.Help", "Content", "en", "guide");
        var startHere = File.ReadAllText(Path.Combine(help, "agents", "start-here.md"));
        var connect = File.ReadAllText(Path.Combine(help, "ai-assistants.md"));
        var workflow = File.ReadAllText(Path.Combine(repository, "plugin", "skills", "motif-workflow", "SKILL.md"));

        Assert.Contains("A CLI call counts as a person", startHere, StringComparison.Ordinal);
        Assert.Contains("act on my behalf", startHere, StringComparison.Ordinal);
        Assert.Contains("`--autonomous`", startHere, StringComparison.Ordinal);
        Assert.Contains("`MOTIF_AGENT` and `MOTIF_LANE` grant or withhold no permission", startHere, StringComparison.Ordinal);
        Assert.DoesNotContain("act on my behalf", connect, StringComparison.Ordinal);
        Assert.Contains("guide:agents/start-here", connect, StringComparison.Ordinal);
        Assert.Contains("through the MCP only", connect, StringComparison.Ordinal);
        Assert.DoesNotContain("MOTIF_AUTONOMOUS", connect, StringComparison.Ordinal);
        Assert.Contains("agents/start-here", workflow, StringComparison.Ordinal);
        Assert.Contains("`agents/start-here`", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("act on my behalf", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("act on my behalf", DefaultInstructions.Text, StringComparison.Ordinal);
        Assert.Contains("guide:agents/start-here", DefaultInstructions.Text, StringComparison.Ordinal);
            }

    [Fact]
    public void MotifWorkflowDocumentsAutonomousEntryPointWithValidRepoReferences()
    {
        var repository = FindRepositoryRoot();
        var workflowDir = Path.Combine(repository, "plugin", "skills", "motif-workflow");
        var entry = File.ReadAllText(Path.Combine(workflowDir, "SKILL.md"));
        var autonomousPath = Path.Combine(workflowDir, "references", "autonomous.md");

        Assert.Contains("## Autonomous", entry, StringComparison.Ordinal);
        Assert.Contains("MOTIF_AUTONOMOUS", entry, StringComparison.Ordinal);
        Assert.Contains("[references/autonomous.md](references/autonomous.md)", entry, StringComparison.Ordinal);
        Assert.True(File.Exists(autonomousPath), "Missing motif-workflow references/autonomous.md.");

        var autonomous = File.ReadAllText(autonomousPath);
        foreach (var marker in new[]
        {
            "help --all --json",
            "find-composer",
            "id convert",
            "nextCursor",
            "compose-batch",
            "[gate]",
            "grammar check",
            "dry-run",
            "proposal trial",
            "apply --proposal",
            "--autonomous",
            "grammar progress",
            "Optional-only Final templates",
            "Stem name on a bare stem",
            "`^0` vs `0`",
            "Ordered conditioned allomorphs",
            "Compound head vs bound member features",
            "One clitic boundary",
        })
            Assert.Contains(marker, autonomous, StringComparison.Ordinal);

        var referencedPaths = Regex.Matches(
            autonomous,
            @"`((?:plugin/skills|src/SIL\.Motif\.Help)/[^`\s]+\.md)`",
            RegexOptions.CultureInvariant);
        Assert.True(referencedPaths.Count >= 10, $"Expected repo recipe references; found {referencedPaths.Count}.");
        foreach (Match match in referencedPaths)
        {
            var relative = match.Groups[1].Value;
            var full = Path.Combine(repository, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Referenced repo path does not exist: {relative}");
        }
    }

    [Fact]
    public void EverySkillLinkStaysInsideItsOwnFolder()
    {
        var skillsRoot = Path.Combine(FindRepositoryRoot(), "plugin", "skills");
        foreach (var skillDirectory in Directory.GetDirectories(skillsRoot))
        {
            var fullSkillDirectory = Path.GetFullPath(skillDirectory);
            var boundary = Path.TrimEndingDirectorySeparator(fullSkillDirectory) + Path.DirectorySeparatorChar;
            foreach (var file in Directory.GetFiles(skillDirectory, "*.md", SearchOption.AllDirectories))
            foreach (Match match in MarkdownLink.Matches(File.ReadAllText(file)))
            {
                var target = match.Groups[1].Value.Trim();
                if (target.StartsWith('<') && target.Contains('>'))
                    target = target[1..target.IndexOf('>')];
                var separator = target.IndexOfAny([' ', '\t', '\r', '\n']);
                if (separator >= 0) target = target[..separator];
                if (target.Length == 0 || Uri.TryCreate(target, UriKind.Absolute, out _)) continue;

                var localPath = Uri.UnescapeDataString(target.Split('#', '?')[0]);
                if (localPath.Length == 0) continue;
                var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, localPath));
                Assert.True(resolved.StartsWith(boundary, PathComparison) ||
                    string.Equals(resolved, fullSkillDirectory, PathComparison),
                    $"Skill links must stay inside {skillDirectory}: {target}");
                Assert.True(File.Exists(resolved) || Directory.Exists(resolved),
                    $"Skill link target does not exist: {target} in {file}");
            }
        }
    }

    [Fact]
    public void EverySkillCrosswalkCopyMatchesTheAuthoredOne()
    {
        var pluginRoot = Path.Combine(FindRepositoryRoot(), "plugin");
        var authored = File.ReadAllBytes(Path.Combine(pluginRoot, "references", "crosswalk.md"));
        var copies = Directory.GetFiles(Path.Combine(pluginRoot, "skills"), "crosswalk.md", SearchOption.AllDirectories);

        Assert.Equal(3, copies.Length);
        foreach (var copy in copies)
            Assert.True(authored.AsSpan().SequenceEqual(File.ReadAllBytes(copy)),
                $"{copy} differs from plugin/references/crosswalk.md; run tools/Sync-SkillCrosswalk.py.");
    }

    [Fact]
    public void PluginDocumentsStateTheRealSkillCount()
    {
        var repository = FindRepositoryRoot();
        var words = new[] { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten" };
        var plural = string.Join('|', words.Skip(5));
        var count = Directory.GetDirectories(Path.Combine(repository, "plugin", "skills")).Length;
        Assert.Equal(SkillNames.Length, count);
        foreach (var document in new[] { "CONTEXT.md", Path.Combine("plugin", "CONTEXT.md") })
        {
            var text = File.ReadAllText(Path.Combine(repository, document));
            foreach (Match match in Regex.Matches(text, @"\b(" + plural + @") skills\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
                Assert.True(string.Equals(match.Groups[1].Value, words[count], StringComparison.OrdinalIgnoreCase),
                    $"{document} says '{match.Value}' but plugin/skills holds {count}.");
        }
    }

    [Fact]
    public void BundledManifestsExposeTheLocalServerWithoutAProjectArgument()
    {
        var repository = FindRepositoryRoot();
        var pluginRoot = Path.Combine(repository, "plugin");
        var claudePlugin = JsonNode.Parse(File.ReadAllText(Path.Combine(pluginRoot, ".claude-plugin", "plugin.json")))!;
        var codexPlugin = JsonNode.Parse(File.ReadAllText(Path.Combine(pluginRoot, "plugin.json")))!;
        var claudeServer = JsonNode.Parse(File.ReadAllText(Path.Combine(pluginRoot, ".mcp.json")))!["mcpServers"]!["motif"]!;
        var codexServer = JsonNode.Parse(File.ReadAllText(Path.Combine(pluginRoot, "mcp.json")))!["mcpServers"]!["motif"]!;
        var claudeMarketplace = JsonNode.Parse(File.ReadAllText(Path.Combine(repository, ".claude-plugin", "marketplace.json")))!;
        var codexMarketplace = JsonNode.Parse(File.ReadAllText(Path.Combine(pluginRoot, ".agents", "plugins", "marketplace.json")))!;

        Assert.Equal("motif", claudePlugin["name"]!.GetValue<string>());
        Assert.Equal("motif", codexPlugin["name"]!.GetValue<string>());
        Assert.Equal("motif", claudeMarketplace["name"]!.GetValue<string>());
        // Claude Code takes a relative plugin source only as a bare string; an object source needs github, url or npm.
        Assert.Equal("./plugin", claudeMarketplace["plugins"]![0]!["source"]!.GetValue<string>());
        Assert.Equal("./", codexMarketplace["plugins"]![0]!["source"]!["path"]!.GetValue<string>());
        foreach (var server in new[] { claudeServer, codexServer })
        {
            Assert.Equal("motif", Path.GetFileNameWithoutExtension(server["command"]!.GetValue<string>()));
            Assert.Equal("mcp", server["args"]![0]!.GetValue<string>());
            Assert.DoesNotContain("--project", server["args"]!.AsArray().Select(value => value!.GetValue<string>()));
        }
    }

    private static bool IsToolSkill(string skillsRoot, string file)
    {
        var relativePath = Path.GetRelativePath(skillsRoot, file);
        var skillName = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return skillName is "grammar" or "motif-workflow" or "parsimony-review" or "grammar-discovery-loop" or "rule-hypothesis-test";
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "plugin", "skills")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not find plugin/skills from the test output directory.");
    }

    private static StringComparison PathComparison => HostPaths.Comparison;
}
