using System.Text.RegularExpressions;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A message or help page that writes out a command names only options that command has.</summary>
public sealed class QuotedCommandOptionTests
{
    [Fact]
    public void EveryCommandWrittenInTheSourceCarriesOnlyOptionsItAccepts()
    {
        // Forms that differ by an option, such as `apply --proposal`, are one command here.
        var accepted = CommandCatalog.CliCommands
            .GroupBy(command => command.Name.Split(" --")[0], StringComparer.Ordinal)
            .ToDictionary(forms => forms.Key, forms => Options(string.Join(' ',
                forms.SelectMany(command => command.Cli!.UsageLines.Append(command.Name)))), StringComparer.Ordinal);
        var names = string.Join('|', accepted.Keys.OrderByDescending(name => name.Length).Select(Regex.Escape));
        // A command in quotes, or after `motif` up to the end of its line or clause.
        var written = new Regex("(['`])(?:motif )?(?<name>" + names + ")(?<rest> [^'`\"\r\n]*)?\\1" +
            "|\\bmotif (?<name>" + names + ")(?<rest> (?:--|<|\\\\?\")(?:(?!\\. | OR )[^'`;,\r\n])*)");
        var checkedCount = 0;
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoPaths.FindRepoRoot(), "src"), "*",
                     SearchOption.AllDirectories)
                     .Where(file => Path.GetExtension(file) is ".cs" or ".md"
                         || string.Equals(Path.GetFileName(file), "refusals.json", StringComparison.OrdinalIgnoreCase))
                     .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                         && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            // Join a message split over several literals, standing in for each value spliced into it.
            var text = Regex.Replace(File.ReadAllText(file), "\"\\s*\\+\\s*(?:[\\w.!]+\\s*\\+\\s*)?\\$?\"", "");
            foreach (Match match in written.Matches(text))
            {
                checkedCount++;
                var command = match.Groups["name"].Value;
                offenders.AddRange(Options(Quoted.Replace(match.Groups["rest"].Value, " ")).Except(accepted[command].Append("--pick"))
                    .Select(option => Path.GetFileName(file) + ": '" + command + "' has no " + option));
            }
        }

        Assert.True(checkedCount > 50, "Only " + checkedCount + " written commands were found.");
        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders.Distinct()));
    }

    private static readonly Regex Quoted = new(@"(?<!\\)""(?:\\.|[^""\\])*""|(?<!\\)'(?:\\.|[^'\\])*'", RegexOptions.CultureInvariant);

    private static HashSet<string> Options(string text) =>
        Regex.Matches(text, "(?<![\\w-])--[a-z][a-z-]*").Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
}
