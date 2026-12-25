using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Cli;

/// <summary>
/// How many positional words a CLI invocation path takes: static commands declare them in
/// <see cref="CliCommandMetadata.Syntax"/>, and dynamic composer verbs fall back to <see cref="CliCommandMetadata.UsageLines"/>.
/// <see cref="Unbounded"/> marks a trailing <c>...</c> list.
/// </summary>
internal static class CliPositionalArity
{
    internal const int Unbounded = int.MaxValue;

    /// <summary>The largest positional count any usage line of the command accepts, or null when no descriptor names it.</summary>
    internal static int? MaxFor(string commandName) => ByCommand.TryGetValue(commandName, out var max) ? max : null;

    /// <summary>
    /// The usage error for a positional the command does not take, or null when the count fits or no catalog command applies.
    /// An extra word can hide the command from <see cref="CliCommandNames.Resolve"/>, so the longest prefix of the words that
    /// still names a command decides. The message names the first extra argument and, when the usage has one
    /// <c>--x &lt;word&gt;</c> flag, suggests it.
    /// </summary>
    internal static string? StrayMessage(string verb, IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals)
    {
        // Retired query subwords carry a target so TryBuildQuery can explain where they moved.
        if (verb == "query" && positionals.FirstOrDefault() is "saved" or "evidence")
            return null;
        for (var take = positionals.Count; take >= 0; take--)
        {
            var commandName = CliCommandNames.Resolve(verb, flags, take == positionals.Count ? positionals : positionals.Take(take).ToList());
            if (MaxFor(commandName) is not { } fromUsage) continue;
            var max = fromUsage;
            if (positionals.Count <= max) return null;
            var stray = positionals[max];
            var descriptor = CommandCatalog.Find(commandName);
            var lines = descriptor?.Cli?.UsageLines ?? [];
            var words = lines
                .SelectMany(line => Regex.Matches(line, @"--([a-z-]+) <word>").Select(match => match.Groups[1].Value))
                .Distinct(StringComparer.Ordinal).ToArray();
            var hint = words.Length == 1 && !flags.ContainsKey(words[0]) ? $" Did you mean --{words[0]} {stray}?" : string.Empty;
            if (commandName == "apply --proposal" && !flags.ContainsKey("proposal")) hint = $" Did you mean apply --proposal {stray}?";
            var takes = max == 0 ? "takes no positional argument" : $"takes at most {max} positional argument{(max == 1 ? string.Empty : "s")}";
            var usage = descriptor is null ? [] : lines.Where(line => IsUsageOf(descriptor, line))
                .Select(line => line.StartsWith("Usage: motif ", StringComparison.Ordinal) ? line[13..] : line)
                .Select(line => line.StartsWith("motif ", StringComparison.Ordinal) ? line[6..] : line);
            return $"motif {commandName} {takes}, but got '{stray}'.{hint}\nUsage: motif {string.Join("\nOR motif ", usage)}";
        }
        return null;
    }

    private static readonly Lazy<IReadOnlyDictionary<string, int>> ByCommandLazy = new(() =>
        CommandCatalog.CliCommands
            .ToDictionary(descriptor => descriptor.Name, MaxForDescriptor, StringComparer.Ordinal));

    /// <summary>The largest positional count a descriptor accepts, reading <see cref="CliCommandMetadata.Syntax"/> when present.</summary>
    internal static int MaxForDescriptor(CommandDescriptor descriptor)
    {
        if (descriptor.Cli?.Syntax is { } syntax)
        {
            var positionals = syntax.Positionals.ToList();
            if (positionals.Any(positional => positional.Variadic)) return Unbounded;
            // StrayMessage passes args[0] as the verb, so every command word after the first counts as a positional.
            var commandWords = syntax.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            return Math.Max(0, commandWords - 1) + positionals.Count;
        }
        return descriptor.Cli!.UsageLines.Where(line => IsUsageOf(descriptor, line)).Select(MaxOfLine).DefaultIfEmpty(0).Max();
    }

    private static IReadOnlyDictionary<string, int> ByCommand => ByCommandLazy.Value;

    /// <summary>The positional count a single usage line documents, taking the widest of its <c>OR</c> alternatives.</summary>
    internal static int MaxOfLine(string line) =>
        line.Split(" OR ", StringSplitOptions.None).Select(MaxOfAlternative).Max();

    /// <summary>True for a usage line that starts with the verb; the prose lines a descriptor carries are not usage.</summary>
    internal static bool IsUsageOf(CommandDescriptor descriptor, string line)
    {
        if (descriptor.Cli is not { } cli) return false;
        var text = line.StartsWith("Usage: ", StringComparison.Ordinal) ? line[7..] : line;
        if (text.StartsWith("motif ", StringComparison.Ordinal)) text = text[6..];
        return text.StartsWith(cli.Verb.Split(' ')[0] + " ", StringComparison.Ordinal);
    }

    internal static int MaxOfAlternative(string alternative)
    {
        if (alternative.StartsWith("Usage: ", StringComparison.Ordinal)) alternative = alternative[7..];
        // Trailing prose is set apart by three spaces.
        alternative = alternative.Split("   ")[0];
        var tokens = Tokenize(alternative.Replace("|--", " | --", StringComparison.Ordinal));
        var index = 0;
        if (index < tokens.Count && tokens[index] == "motif") index++;
        var count = 0;
        var inPrefix = true;
        var first = true;
        for (; index < tokens.Count; index++)
        {
            var token = tokens[index];
            var bare = token.TrimStart('[', '(').TrimEnd(']', ')', ',');
            // A bare `--` hands the rest to a forwarded program, which is not a Motif positional.
            if (bare == "--") break;
            if (bare.StartsWith("--", StringComparison.Ordinal))
            {
                inPrefix = false;
                // A flag takes the next token as its value unless that token is another flag or opens a group.
                var closed = token.EndsWith(']') || token.EndsWith(')');
                if (!closed && index + 1 < tokens.Count && IsValue(tokens[index + 1]))
                {
                    index++;
                    // Alternative spellings of the value: `<file.md | ->`.
                    while (!tokens[index].EndsWith(']') && index + 2 < tokens.Count && tokens[index + 1] == "|" && IsValue(tokens[index + 2]))
                        index += 2;
                }
                continue;
            }
            if (bare is "|" or "" or "or" or "in" or "place" or "of" or "..." or "...]") continue;
            var isPlaceholder = bare.StartsWith('<') || bare.EndsWith("...", StringComparison.Ordinal);
            if (inPrefix && !isPlaceholder)
            {
                if (first) first = false; else count++;
                continue;
            }
            inPrefix = false;
            if (bare.EndsWith("...", StringComparison.Ordinal)) return Unbounded;
            count++;
        }
        return count;
    }

    // A bracketed word right behind a flag, like `[true|false]`, is that flag's optional value.
    private static bool IsValue(string token) =>
        token.StartsWith('[')
            ? token.EndsWith(']') && token.IndexOf('[', 1) < 0 && !token.Contains("--", StringComparison.Ordinal)
            : !token.StartsWith('(') && !token.StartsWith("--", StringComparison.Ordinal) && token != "|";

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        char quote = '\0';
        foreach (var c in text)
        {
            if (quote != '\0')
            {
                current.Append(c);
                if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') { quote = c; current.Append(c); }
            else if (c == ' ')
            {
                if (current.Length > 0) tokens.Add(current.ToString());
                current.Clear();
            }
            else current.Append(c);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}
