using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;

namespace SIL.Motif.Cli;

/// <summary>
/// The flag check for a CLI command: a flag it does not declare is unknown. Static commands declare typed options in
/// <see cref="CliCommandMetadata.Syntax"/>; dynamic composer verbs fall back to scanning <c>--x</c> words in
/// <see cref="CliCommandMetadata.UsageLines"/>.
/// </summary>
internal static class CliFlagCheck
{
    // Flags every verb takes.
    private static readonly string[] Global = ["json", "pick", "autonomous"];

    // Interpreted: it scans the usage lines once per process, which costs less than compiling it.
    private static readonly Regex FlagWord = new(@"(?<![\w-])--([a-z][a-z0-9-]*)");

    /// <summary>The command words before its first flag, so <c>dry-run --wait</c> joins <c>dry-run</c>.</summary>
    private static string Family(string commandName) =>
        string.Join(' ', commandName.Split(' ').TakeWhile(word => !word.StartsWith("--", StringComparison.Ordinal)));

    internal static IEnumerable<string> FlagsIn(CommandDescriptor descriptor) =>
        descriptor.Cli!.Syntax is { } syntax
            ? syntax.FlagNames.Distinct(StringComparer.Ordinal)
            : descriptor.Cli.UsageLines.Append(descriptor.Name)
                .SelectMany(line => FlagWord.Matches(line).Select(match => match.Groups[1].Value));

    private static readonly Lazy<IReadOnlyDictionary<string, string[]>> ByFamilyLazy = new(() =>
        CommandCatalog.CliCommands.GroupBy(descriptor => Family(descriptor.Name), StringComparer.Ordinal).ToDictionary(
            group => group.Key,
            group => group.SelectMany(FlagsIn).Concat(Global).Distinct(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal));

    private static readonly Lazy<IReadOnlyDictionary<string, string[]>> DeclaredByCommandLazy = new(() =>
        CommandCatalog.CliCommands.ToDictionary(
            descriptor => descriptor.Name,
            descriptor => FlagsIn(descriptor).Distinct(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal));

    /// <summary>The families whose first word is <paramref name="verb"/> (the verb itself and its subverbs).</summary>
    internal static IEnumerable<string> FamiliesStartingWith(string verb) =>
        ByFamilyLazy.Value.Keys.Where(family => family == verb || family.StartsWith(verb + " ", StringComparison.Ordinal));

    /// <summary>The flags a catalogued command declares (including global flags), or null when no descriptor names it.</summary>
    internal static IReadOnlyList<string>? KnownFlags(string commandName) =>
        ByFamilyLazy.Value.TryGetValue(Family(commandName), out var known) ? known : null;

    /// <summary>The flags declared directly on <paramref name="commandName"/>'s usage lines (without global flags).</summary>
    internal static IReadOnlyList<string>? DeclaredFlags(string commandName) =>
        DeclaredByCommandLazy.Value.TryGetValue(commandName, out var declared) ? declared : null;

    private static readonly Lazy<HashSet<string>> AllFlagsLazy = new(() =>
        ByFamilyLazy.Value.Values.SelectMany(flags => flags).ToHashSet(StringComparer.Ordinal));

    /// <summary>True when <paramref name="name"/> is a declared flag name on any catalogued command.</summary>
    internal static bool IsKnownFlagName(string name) => AllFlagsLazy.Value.Contains(name);

    private static bool IsNearKnownFlag(string name) =>
        AllFlagsLazy.Value.Any(flag => Math.Abs(flag.Length - name.Length) <= 2 && Distance(name, flag) <= 2);

    /// <summary>
    /// True for a bare 22-character canonical id starting with <c>--</c> that has canonical zero trailing bits
    /// and neither matches nor sits within edit distance 2 of any declared CLI flag name.
    /// </summary>
    internal static bool IsPlainCanonicalId(string token) =>
        token.StartsWith("--", StringComparison.Ordinal) &&
        token.Length == CanonicalId.SuffixLength &&
        CanonicalId.TryParse(token, out var parsed) &&
        parsed.CanonicalSuffix == parsed.Suffix &&
        !IsKnownFlagName(token[2..]) &&
        !IsNearKnownFlag(token[2..]);

    /// <summary>
    /// The refusal for the first flag the command does not declare, or null when every flag is declared or the command has
    /// no descriptor. The message names the flag and, within edit distance 2 of a declared one, suggests it; the usage line is
    /// <paramref name="usage"/> for the caller's <c>next</c>.
    /// </summary>
    internal static (string Message, string Usage)? Unknown(string commandName, IEnumerable<string> flags)
    {
        if (KnownFlags(commandName) is not { } known) return null;
        var unknown = flags.FirstOrDefault(flag =>
            !known.Contains(flag, StringComparer.Ordinal) && !IsPlainCanonicalId("--" + flag));
        if (unknown is null) return null;
        if (unknown.Contains('='))
        {
            var split = unknown.IndexOf('=');
            return ($"motif {commandName} takes a flag and its value as two words, so --{unknown} is not a flag; nothing was run. " +
                $"Write --{unknown[..split]} {unknown[(split + 1)..]}, not --{unknown}.", UsageOf(commandName));
        }
        var near = known
            .Select(flag => (Flag: flag, Distance: Distance(unknown, flag))).Where(pair => pair.Distance <= 2)
            .OrderBy(pair => pair.Distance).ThenBy(pair => pair.Flag, StringComparer.Ordinal).FirstOrDefault();
        var hint = near.Flag is null ? string.Empty : $" Did you mean --{near.Flag}?";
        if (RejectedFlagRemedy(Family(commandName), unknown) is { } remedy) hint += " " + remedy;
        return ($"motif {commandName} has no flag --{unknown}; nothing was run.{hint}", UsageOf(commandName));
    }

    // Flags a verb never takes, with the advice to give instead.
    private static readonly (string Family, Func<string, bool> Matches, Func<string, string> Remedy)[] RejectedFlags =
    [
        ("apply", flag => flag.StartsWith("expect-", StringComparison.Ordinal) || flag.StartsWith("max-doubled", StringComparison.Ordinal),
            flag => $"Apply uses the sets declared on its gate Trial. Declare --{flag} on the Trial: 'motif trial ... --wait --expect-loss <file> " +
                "--expect-gold-doubled <file> --expect-capped <file> --expect-gain <file> --expect-open <file> --expect-work <reason>', or afterwards 'motif proposal trial --project <fwdata> " +
                "<proposalId> --refresh-report [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-open <file>] [--expect-work <reason>]', then run apply again."),
        ("trial", flag => flag is "all-words" or "review-set" or "no-base-sample" or "touched" or "siblings",
            flag => "A Trial measures the Affected Set and a canary. Use --scope all to parse every word of the Texts and the corpus."),
        ("trial", flag => flag == "words",
            _ => "A Trial measures the Affected Set and a canary. Use --scope all to parse every word of the Texts and the corpus, or 'motif assess --words' to measure named words."),
        ("proposal comment edit", flag => flag is "author" or "person", _ => OnlyAddTakesAuthor),
        ("proposal comment delete", flag => flag is "author" or "person", _ => OnlyAddTakesAuthor),
        ("proposal rationale", flag => flag == "clear", _ => "A Rationale cannot be cleared, only rewritten: give --text or --file."),
        ("query forms", flag => QueryRunLine.MovedRemedy(flag) is not null, flag => $"--{flag} {QueryRunLine.MovedRemedy(flag)}"),
        ("query wordforms", flag => QueryRunLine.MovedRemedy(flag) is not null, flag => $"--{flag} {QueryRunLine.MovedRemedy(flag)}"),
    ];

    private const string OnlyAddTakesAuthor = "Only 'proposal comment add' takes --author or --person; an edit or delete is the person's own.";

    private static string? RejectedFlagRemedy(string family, string flag) =>
        RejectedFlags.FirstOrDefault(entry => entry.Family == family && entry.Matches(flag)).Remedy?.Invoke(flag);

    private static string UsageOf(string commandName)
    {
        var usage = CommandCatalog.Find(commandName) is { Cli: not null } exact
            ? exact.Cli.UsageLines.Where(line => CliPositionalArity.IsUsageOf(exact, line)).ToList()
            : [];
        if (usage.Count == 0)
            usage = CommandCatalog.CliCommands.Where(descriptor => Family(descriptor.Name) == Family(commandName))
                .SelectMany(descriptor => descriptor.Cli!.UsageLines.Where(line => CliPositionalArity.IsUsageOf(descriptor, line))).ToList();
        usage = usage.Select(line => line.StartsWith("Usage: ", StringComparison.Ordinal) ? line[7..] : line)
            .Select(line => line.StartsWith("motif ", StringComparison.Ordinal) ? line : "motif " + line).ToList();
        return "Usage: " + string.Join(" OR ", usage);
    }

    internal static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var previous = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var saved = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = saved;
            }
        }
        return row[b.Length];
    }
}
