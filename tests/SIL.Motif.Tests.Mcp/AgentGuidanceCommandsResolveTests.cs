using System.Text.RegularExpressions;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>
/// Pins what agents are told to call against what exists: every <c>motif_*</c> tool and every
/// <c>motif &lt;verb&gt;</c> command (and its flags, for verbs with a usage line) named in the shipped plugin and the Help guide and command pages resolves,
/// and every tool the default profile exposes is named in a skill. A retired verb left in a skill fails here.
/// </summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class AgentGuidanceCommandsResolveTests
{
    private static readonly Regex ToolName = new(@"\bmotif_[a-z][a-z0-9_]*\b", RegexOptions.CultureInvariant);
    private static readonly Regex CodeSpan = new(@"```.*?```|`[^`\n]+`", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    // `run: motif ...` is stored Guide text, and `motif mcp` is the client's server launch.
    private static readonly Regex Invocation = new(@"(?<![\w:] )(?<![\w-])motif ((?!mcp\b)[a-z][a-z-]*(?: [a-z][a-z-]*)*)((?: [^\s`]+)*)", RegexOptions.CultureInvariant);
    private static readonly Regex Flag = new(@"(?<![\w-])--[a-z][a-z-]*", RegexOptions.CultureInvariant);
    private static readonly Regex Quoted = new(@"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'", RegexOptions.CultureInvariant);
    private static readonly string[] GlobalFlags = ["--json", "--project", "--help", "--pick", "--all", "--full"];

    [Fact]
    public void EveryToolNamedInShippedGuidanceIsATool()
    {
        var problems = GuidanceFiles().SelectMany(file => ToolName.Matches(File.ReadAllText(file))
                .Select(match => match.Value).Distinct(StringComparer.Ordinal)
                .Where(name => !AgentTools.Names.Contains(name))
                .Select(name => $"{Relative(file)}: {name}"))
            .ToArray();

        Assert.True(problems.Length == 0, "These tools do not exist: " + string.Join("; ", problems));
    }

    [Fact]
    public void EveryCliCommandNamedInShippedGuidanceResolvesAgainstTheCatalogWithKnownFlags()
    {
        var commandNames = CommandCatalog.All.Select(command => command.Name).ToHashSet(StringComparer.Ordinal);
        var usageVerbs = CommandCatalog.CliCommands.Select(command => command.Cli!.Verb.Split(' ')[0]).ToHashSet(StringComparer.Ordinal);
        // evidence, project and record dispatch through CommandCatalog, with no usage line.
        var verbs = usageVerbs.Concat(commandNames.Select(name => name.Split(' ')[0])).ToHashSet(StringComparer.Ordinal);
        var subjects = ReadSubjects.All.Select(subject => subject.Name).ToHashSet(StringComparer.Ordinal);
        var checkedCommands = 0;
        var problems = new List<string>();
        foreach (var file in GuidanceFiles())
            foreach (var span in CodeSpans(File.ReadAllText(file)))
                foreach (Match call in Invocation.Matches(span))
                {
                    checkedCommands++;
                    var words = call.Groups[1].Value.Split(' ');
                    var where = $"{Relative(file)}: motif {call.Groups[1].Value}{call.Groups[2].Value}";
                    var verb = words[0];
                    if (verb != "help" && !verbs.Contains(verb)) { problems.Add($"{where} (no such verb '{verb}')"); continue; }
                    var matched = verb;
                    foreach (var word in words.Skip(1))
                    {
                        var next = matched + " " + word;
                        if (commandNames.Any(name => name == next || name.StartsWith(next + " ", StringComparison.Ordinal))) { matched = next; continue; }
                        if (matched == "query" && word == "wordforms") break; // a source of query forms, read by the same command
                        var nested = commandNames.Any(name => name.StartsWith(matched + " ", StringComparison.Ordinal));
                        var subject = matched == "query" && subjects.Contains(word);
                        if (nested && !subject && !commandNames.Contains(matched) && verb != "help")
                            problems.Add($"{where} ('{next}' is not a command)");
                        break;
                    }
                    if (!usageVerbs.Contains(verb)) continue;
                    // `proposal trial` is its own catalogued verb; use its usage lines when present.
                    var owned = CommandCatalog.CliCommands.Where(command => command.Cli!.Verb == verb || command.Cli.Verb.StartsWith(verb + " ", StringComparison.Ordinal)).ToArray();
                    var narrowed = owned.Where(command => command.Name == matched || command.Name.StartsWith(matched + " ", StringComparison.Ordinal)).ToArray();
                    var usage = string.Join(' ', (narrowed.Length > 0 ? narrowed : owned).SelectMany(command => command.Cli!.UsageLines));
                    var known = Flag.Matches(usage).Select(flag => flag.Value).Concat(GlobalFlags).ToHashSet(StringComparer.Ordinal);
                    var args = Quoted.Replace(call.Groups[2].Value.Split(" -- ")[0], " ");
                    problems.AddRange(Flag.Matches(args).Select(flag => flag.Value).Distinct(StringComparer.Ordinal)
                        .Where(flag => !known.Contains(flag)).Select(flag => $"{where} (unknown flag {flag})"));
                }

        Assert.True(checkedCommands > 15, $"Expected the guidance to name CLI commands; found {checkedCommands}.");
        Assert.True(problems.Count == 0, "Stale commands in shipped guidance: " + string.Join("; ", problems));
    }

    [Fact]
    public void EveryDefaultProfileToolIsNamedInASkill()
    {
        var skills = string.Concat(Directory.GetFiles(Path.Combine(FindRepositoryRoot(), "plugin", "skills"), "*.md", SearchOption.AllDirectories)
            .Select(File.ReadAllText));
        var missing = ToolProfile.Builtin.Tools.Select(selection => selection.Tool)
            .Where(tool => !Regex.IsMatch(skills, $@"\b{Regex.Escape(tool)}\b", RegexOptions.CultureInvariant)).ToArray();

        Assert.True(missing.Length == 0, "Default-profile tools no skill names: " + string.Join(", ", missing));
    }

    private static IEnumerable<string> CodeSpans(string text) =>
        CodeSpan.Matches(text).Select(match => match.Value.Trim('`'));

    private static string[] GuidanceFiles()
    {
        var root = FindRepositoryRoot();
        var guide = Path.Combine(root, "src", "SIL.Motif.Help", "Content", "en", "guide");
        return Directory.GetFiles(Path.Combine(root, "plugin"), "*.md", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Path.Combine(guide, "agents"), "*.md", SearchOption.AllDirectories))
            .Append(Path.Combine(guide, "ai-assistants.md"))
            .Concat(Directory.GetFiles(Path.Combine(root, "src", "SIL.Motif.Help", "Content", "en", "commands"), "*.md", SearchOption.AllDirectories))
            .ToArray();
    }

    private static string Relative(string file) => Path.GetRelativePath(FindRepositoryRoot(), file).Replace('\\', '/');

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "plugin", "skills")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not find plugin/skills from the test output directory.");
    }
}
