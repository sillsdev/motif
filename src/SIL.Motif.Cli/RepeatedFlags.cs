using System.Text.RegularExpressions;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Cli;

/// <summary>The message for a flag given twice whose values do not join.</summary>
internal static class RepeatedFlags
{
    // Lists whose usage placeholder does not show the comma.
    private static readonly string[] UnmarkedLists = ["cite", "select", "group", "fold"];

    private const string CorpusPrefix = "corpus:";

    /// <summary>
    /// Says that <c>--<paramref name="flag"/></c> was given more than once and, when <paramref name="commandName"/> reads it
    /// as a comma-separated list, how to write <paramref name="values"/> as one.
    /// </summary>
    internal static string Message(string commandName, IReadOnlyList<string> positionals, string flag, IReadOnlyList<string> values)
    {
        var message = $"--{flag} was given more than once; nothing was run.";
        if (!IsList(commandName, positionals, flag, values) || values.Contains("true"))
            return message + " Give it once.";
        var joined = flag == "in"
            ? CorpusPrefix + string.Join(',', values.Select(value => value[CorpusPrefix.Length..]))
            : string.Join(',', values);
        if (joined.Any(char.IsWhiteSpace)) joined = "\"" + joined.Replace("\"", "\\\"") + "\"";
        return message + $" Give it once, with the values separated by commas: --{flag} {joined}";
    }

    private static bool IsList(string commandName, IReadOnlyList<string> positionals, string flag,
        IReadOnlyList<string> values)
    {
        // A global option is in no usage line, and a corpus source's placeholder does not show the comma.
        if (flag == "pick") return true;
        if (flag == "in") return values.All(value => value.StartsWith(CorpusPrefix, StringComparison.Ordinal));
        if (CommandCatalog.Find(commandName)?.Cli is not { } cli) return false;
        // Words sort by several columns; every other read sorts by one.
        if (flag == "sort") return positionals is ["words", ..];
        var placeholder = new Regex($@"--{Regex.Escape(flag)} (<[^>]*>(\[[^\]]*\])?)");
        return cli.UsageLines.SelectMany(line => placeholder.Matches(line))
            .Any(match => UnmarkedLists.Contains(flag) || match.Groups[1].Value.Contains(','));
    }
}
