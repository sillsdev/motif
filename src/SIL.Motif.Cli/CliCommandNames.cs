using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host.Parsimony;

namespace SIL.Motif.Cli;

/// <summary>Maps a verb with its flags and positionals to the catalog command name the surface gate checks.</summary>
internal static class CliCommandNames
{
    private static readonly Lazy<(HashSet<string> CommandPrefixes, HashSet<string> IntermediatePrefixes,
        HashSet<string> FlagVariantPrefixes)> TableLazy = new(BuildTable);

    private static (HashSet<string>, HashSet<string>, HashSet<string>) BuildTable()
    {
        var commandPrefixes = new HashSet<string>(StringComparer.Ordinal);
        var intermediatePrefixes = new HashSet<string>(StringComparer.Ordinal);
        var flagVariantPrefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var command in CommandCatalog.CliCommands)
        {
            if (command.Name == "query subject") continue;
            var prefix = WordPrefix(command.Name);
            commandPrefixes.Add(prefix);
            if (command.Name.Contains(" --", StringComparison.Ordinal))
                flagVariantPrefixes.Add(prefix);
            var words = prefix.Split(' ');
            for (var length = 1; length <= words.Length; length++)
                intermediatePrefixes.Add(string.Join(' ', words.Take(length)));
        }
        return (commandPrefixes, intermediatePrefixes, flagVariantPrefixes);
    }

    private static string WordPrefix(string commandName)
    {
        var cut = commandName.IndexOf(" --", StringComparison.Ordinal);
        return cut < 0 ? commandName : commandName[..cut];
    }

    internal static string Resolve(string verb, IReadOnlyDictionary<string, string> flags,
        IReadOnlyList<string> positionals)
    {
        if (verb == "query")
        {
            if (SubjectQueryCli.Handles(positionals)) return "query subject";
            if (positionals.FirstOrDefault() is "forms" or "wordforms" or "saved" or "evidence" ||
                flags.ContainsKey("schema") || flags.ContainsKey("query-json"))
                return "query forms";
            return "query";
        }

        var (commandPrefixes, intermediatePrefixes, flagVariantPrefixes) = TableLazy.Value;
        var matched = verb;
        var candidate = verb;
        foreach (var word in positionals)
        {
            candidate = candidate + " " + word;
            if (!intermediatePrefixes.Contains(candidate)) break;
            if (commandPrefixes.Contains(candidate)) matched = candidate;
        }
        return flagVariantPrefixes.Contains(matched) ? ResolveFlagVariant(matched, flags) : matched;
    }

    private static string ResolveFlagVariant(string prefix, IReadOnlyDictionary<string, string> flags) => prefix switch
    {
        "apply" => flags.ContainsKey("all-pending") ? "apply --all-pending" : "apply --proposal",
        "delete" or "reject" or "reopen" => prefix + " --proposal",
        "wordform dispose" => flags.ContainsKey("from-file") ? "wordform dispose --from-file" : prefix,
        "project tag" => flags.ContainsKey("set") ? "project tag --set" : prefix,
        "current set" => flags.ContainsKey("clear") ? "current set --clear" : prefix,
        "report" => flags.ContainsKey("list-kinds") ? "report --list-kinds" : prefix,
        "dry-run" => flags.ContainsKey("wait") ? "dry-run --wait" : prefix,
        "trial" => flags.ContainsKey("pending") ? "trial --pending"
            : flags.ContainsKey("wait") ? "trial --wait" : prefix,
        "parsimony" => flags.ContainsKey("rule-attempts") ? "parsimony --rule-attempts"
            : flags.ContainsKey("dry-run")
                ? (flags.ContainsKey("wait") ? "parsimony --dry-run --wait" : "parsimony --dry-run")
            : flags.ContainsKey("group") ? "parsimony --group"
            : flags.ContainsKey("wait")
                ? (flags.GetValueOrDefault("measure") == ParsimonyAdmission.AllMeasures
                    ? "parsimony --measure all --wait" : "parsimony --wait")
            : prefix,
        _ => prefix,
    };
}
