using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli;

/// <summary>The result of parsing CLI tokens against a <see cref="CliCommandSyntax"/> declaration.</summary>
internal sealed record CliParseResult(
    IReadOnlyDictionary<string, IReadOnlyList<string>> Values,
    IReadOnlyList<string> Positionals,
    IReadOnlyList<string> Forwarded,
    string? Error)
{
    internal bool Ok => Error is null;

    internal bool HasOption(string name) => Values.ContainsKey(name);

    internal bool GetFlag(string name) =>
        Values.TryGetValue(name, out var list) && list.Count > 0 &&
        !string.Equals(list[^1], "false", StringComparison.OrdinalIgnoreCase);

    internal string? GetValue(string name) =>
        Values.TryGetValue(name, out var list) && list.Count > 0 ? list[^1] : null;

    internal bool TryGetValue(string name, [NotNullWhen(true)] out string? value)
    {
        if (Values.TryGetValue(name, out var list) && list.Count > 0)
        {
            value = list[^1];
            return true;
        }
        value = null;
        return false;
    }

    internal IReadOnlyList<string> GetValues(string name) =>
        Values.TryGetValue(name, out var list) ? list : Array.Empty<string>();
}

/// <summary>Pure, zero-reflection parser driven directly by <see cref="CliCommandSyntax"/>.</summary>
internal static class CliOptionParser
{
    private static readonly CliOptionSpec PickOption = new("pick", CliOptionKind.Value, Placeholder: "<fields>");
    private static readonly CliOptionSpec AutonomousOption = new("autonomous", CliOptionKind.Flag, AcceptsExplicitBool: true);
    private static readonly CliOptionSpec JsonOption = new("json", CliOptionKind.Flag);

    /// <summary>
    /// Parses <paramref name="tokens"/> against <paramref name="syntax"/>.
    /// When <paramref name="commandWordCount"/> is positive, the first that many non-flag words (subverb words) are skipped.
    /// </summary>
    internal static CliParseResult Parse(
        CliCommandSyntax syntax,
        IReadOnlyList<string> tokens,
        int commandWordCount = 0,
        bool enforceRequired = true,
        bool enforceGroups = true)
    {
        var specsByName = new Dictionary<string, CliOptionSpec>(StringComparer.Ordinal);
        foreach (var option in syntax.Options)
            Register(specsByName, option);
        if (syntax.IncludeJson && !specsByName.ContainsKey(JsonOption.Name))
            Register(specsByName, JsonOption);
        if (!specsByName.ContainsKey(PickOption.Name))
            Register(specsByName, PickOption);
        if (!specsByName.ContainsKey(AutonomousOption.Name))
            Register(specsByName, AutonomousOption);

        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var rawPositionals = new List<string>();
        IReadOnlyList<string> forwarded = Array.Empty<string>();

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token == "--")
            {
                forwarded = tokens.Skip(i + 1).ToArray();
                break;
            }
            if (!token.StartsWith("--", StringComparison.Ordinal) || CliFlagCheck.IsPlainCanonicalId(token))
            {
                rawPositionals.Add(token);
                continue;
            }

            var rawName = token[2..];
            var equals = rawName.IndexOf('=');
            if (equals >= 0)
            {
                var flagName = rawName[..equals];
                var flagValue = rawName[(equals + 1)..];
                return Fail($"motif {syntax.Command} takes a flag and its value as two words, so {token} is not a flag; nothing was run. " +
                    $"Write --{flagName} {flagValue}, not {token}.");
            }
            if (!specsByName.TryGetValue(rawName, out var spec))
                return Fail($"motif {syntax.Command} has no flag --{rawName}; nothing was run.");

            if (spec.Kind != CliOptionKind.RepeatableValue && values.ContainsKey(spec.Name))
                return Fail($"--{spec.Name} was given more than once; nothing was run. Give it once.");

            string value;
            switch (spec.Kind)
            {
                case CliOptionKind.Flag:
                    value = spec.AcceptsExplicitBool && i + 1 < tokens.Count && tokens[i + 1] is "true" or "false"
                        ? tokens[++i]
                        : "true";
                    break;
                case CliOptionKind.OptionalValue:
                    value = HasValueToken(tokens, i + 1) ? NormalizeValue(spec.Name, tokens[++i]) : "true";
                    break;
                case CliOptionKind.Value:
                case CliOptionKind.RepeatableValue:
                    if (!HasValueToken(tokens, i + 1))
                        return Fail($"--{spec.Name} requires a value; nothing was run.");
                    value = NormalizeValue(spec.Name, tokens[++i]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(syntax), spec.Kind, null);
            }

            if (!values.TryGetValue(spec.Name, out var list))
                values[spec.Name] = list = [];
            list.Add(value);
        }

        var positionals = commandWordCount <= 0
            ? rawPositionals
            : rawPositionals.Skip(commandWordCount).ToList();

        foreach (var group in enforceGroups ? syntax.Groups : [])
        {
            var present = group.Options.Count(option => values.ContainsKey(option.Name));
            if (group.OneOf)
            {
                if (present > 1 || (enforceRequired && group.Required && present == 0))
                {
                    var quantifier = group.Required ? "exactly" : "at most";
                    return Fail($"motif {syntax.Command} requires {quantifier} one of {group.Render()}.");
                }
                continue;
            }
            if (group.Nested)
            {
                var gate = group.Options[0];
                if (!values.ContainsKey(gate.Name) && present > 0)
                    return Fail($"motif {syntax.Command} requires --{gate.Name} with {group.Render()}.");
                if (enforceRequired && group.Required && !values.ContainsKey(gate.Name))
                    return Fail($"motif {syntax.Command} requires {group.Render()}.");
                continue;
            }
            if (group.AllOrNone && present > 0 && present < group.Options.Count)
            {
                var missing = group.Options.Where(option => !values.ContainsKey(option.Name)).Select(option => "--" + option.Name);
                return Fail($"motif {syntax.Command} requires {string.Join(", ", missing)} with the rest of its option group.");
            }
            if (enforceRequired && group.Required && present == 0)
                return Fail($"motif {syntax.Command} requires {group.Render()}.");
        }

        if (enforceRequired)
        {
            foreach (var option in syntax.Options.Where(option => option.Required))
                if (!values.ContainsKey(option.Name))
                    return Fail($"motif {syntax.Command} requires --{option.Name}.");
        }

        var declaredPositionals = syntax.Positionals.ToList();
        var requiredPositionals = declaredPositionals.Count(positional => positional.Required);
        if (enforceRequired && positionals.Count < requiredPositionals)
            return Fail($"motif {syntax.Command} requires {declaredPositionals[positionals.Count].Placeholder}.");
        if (!declaredPositionals.Any(positional => positional.Variadic) && positionals.Count > declaredPositionals.Count)
            return Fail($"motif {syntax.Command} takes at most {declaredPositionals.Count} positional argument(s), but got '{positionals[declaredPositionals.Count]}'.");

        var readOnly = values.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal);
        return new CliParseResult(readOnly, positionals, forwarded, null);
    }

    private static void Register(Dictionary<string, CliOptionSpec> table, CliOptionSpec spec)
    {
        foreach (var name in spec.AllNames())
        {
            if (!table.TryAdd(name, spec))
                throw new InvalidOperationException($"Duplicate CLI option name '--{name}'.");
        }
    }

    /// <summary>Normalizes word and text option values to NFD so decomposed matching stays consistent (ADR 0037).</summary>
    internal static string NormalizeValue(string name, string value) =>
        name is "word" or "morpheme" or "with" or "expect" or "filter" ? OutputText.Nfd(value) : value;

    private static bool HasValueToken(IReadOnlyList<string> tokens, int index) =>
        index < tokens.Count &&
        (!tokens[index].StartsWith("--", StringComparison.Ordinal) || CanonicalId.TryParse(tokens[index], out _));

    private static CliParseResult Fail(string error) =>
        new(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), Array.Empty<string>(), Array.Empty<string>(), error);
}
