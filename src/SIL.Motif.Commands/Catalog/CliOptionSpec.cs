using System;
using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Commands.Catalog;

/// <summary>How a declared CLI option consumes arguments.</summary>
public enum CliOptionKind
{
    /// <summary>A boolean switch with no value (e.g. <c>--match-by-name</c>).</summary>
    Flag,
    /// <summary>An option taking a single value (e.g. <c>--project &lt;fwdata&gt;</c>).</summary>
    Value,
    /// <summary>An option that may be repeated to collect multiple values.</summary>
    RepeatableValue,
    /// <summary>A flag that optionally consumes the next token as its value.</summary>
    OptionalValue,
}

/// <summary>A single declared CLI option (name, shape, aliases, and usage rendering).</summary>
public sealed record CliOptionSpec(
    string Name,
    CliOptionKind Kind,
    bool Required = false,
    string? Placeholder = null,
    IReadOnlyList<string>? Aliases = null,
    bool AcceptsExplicitBool = false,
    bool OmitFromUsage = false)
{
    /// <summary>Renders this option's standalone usage fragment without outer optional brackets.</summary>
    public string RenderCore() => Kind switch
    {
        CliOptionKind.Flag => $"--{Name}",
        CliOptionKind.Value or CliOptionKind.RepeatableValue => $"--{Name} {Placeholder}",
        CliOptionKind.OptionalValue => $"--{Name} [{Placeholder}]",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind), Kind, null),
    };

    /// <summary>Renders this option's usage fragment, wrapping optional options in brackets.</summary>
    public string Render() => Required ? RenderCore() : $"[{RenderCore()}]";

    /// <summary>All long names accepted for this option: <see cref="Name"/> followed by any <see cref="Aliases"/>.</summary>
    public IEnumerable<string> AllNames() => Aliases is null ? [Name] : Aliases.Prepend(Name);
}

/// <summary>A declared positional argument in a CLI command's syntax.</summary>
public sealed record CliPositionalSpec(string Placeholder, bool Required = true, bool Variadic = false)
{
    /// <summary>Renders this positional's usage fragment.</summary>
    public string Render() => Required ? Placeholder : $"[{Placeholder}]";
}

/// <summary>A group of options rendered together in usage text (e.g. <c>[--apply --plan &lt;planId&gt;]</c>).</summary>
public sealed record CliOptionGroup(
    IReadOnlyList<CliOptionSpec> Options,
    bool Required = false,
    bool AllOrNone = false,
    bool OneOf = false,
    bool Nested = false)
{
    /// <summary>Renders this option group's usage fragment.</summary>
    public string Render()
    {
        if (OneOf)
        {
            var choices = string.Join(" | ", Options.Select(option => option.RenderCore()));
            return Required ? $"({choices})" : $"[{choices}]";
        }
        if (Nested)
        {
            var gate = Options[0].RenderCore();
            var tail = string.Join(' ', Options.Skip(1).Select(option => option.Render()));
            var nested = tail.Length == 0 ? gate : $"{gate} {tail}";
            return Required ? nested : $"[{nested}]";
        }
        var inner = string.Join(' ', Options.Select(option => option.RenderCore()));
        return Required ? inner : $"[{inner}]";
    }
}

/// <summary>One ordered element in a <see cref="CliCommandSyntax"/> declaration.</summary>
public abstract record CliSyntaxItem
{
    /// <summary>A standalone option.</summary>
    public sealed record Option(CliOptionSpec Spec) : CliSyntaxItem;
    /// <summary>A positional argument.</summary>
    public sealed record Positional(CliPositionalSpec Spec) : CliSyntaxItem;
    /// <summary>A grouped set of options.</summary>
    public sealed record Group(CliOptionGroup Spec) : CliSyntaxItem;
}

/// <summary>
/// Single typed declaration of a CLI command's options, positionals, and groups.
/// Usage text, flag validation, positional arity, and argument parsing all derive from this record.
/// </summary>
public sealed record CliCommandSyntax(
    string Command,
    IReadOnlyList<CliSyntaxItem> Items,
    bool IncludeJson = true,
    string UsagePrefix = "")
{
    /// <summary>Every option declared directly or inside a group.</summary>
    public IEnumerable<CliOptionSpec> Options =>
        Items.SelectMany<CliSyntaxItem, CliOptionSpec>(item => item switch
        {
            CliSyntaxItem.Option option => [option.Spec],
            CliSyntaxItem.Group group => group.Spec.Options,
            _ => [],
        });

    /// <summary>Every positional declared in order.</summary>
    public IEnumerable<CliPositionalSpec> Positionals =>
        Items.OfType<CliSyntaxItem.Positional>().Select(item => item.Spec);

    /// <summary>Every option group declared in order.</summary>
    public IEnumerable<CliOptionGroup> Groups =>
        Items.OfType<CliSyntaxItem.Group>().Select(item => item.Spec);

    /// <summary>Every long flag name declared by this syntax (including aliases and <c>json</c> when <see cref="IncludeJson"/>).</summary>
    public IEnumerable<string> FlagNames =>
        IncludeJson ? Options.SelectMany(option => option.AllNames()).Append("json") : Options.SelectMany(option => option.AllNames());

    /// <summary>Renders the single usage line for this command.</summary>
    public string RenderUsage()
    {
        var parts = new List<string>(Items.Count + 2) { UsagePrefix + Command };
        foreach (var item in Items)
        {
            if (item is CliSyntaxItem.Option { Spec.OmitFromUsage: true }) continue;
            parts.Add(item switch
            {
                CliSyntaxItem.Option option => option.Spec.Render(),
                CliSyntaxItem.Positional positional => positional.Spec.Render(),
                CliSyntaxItem.Group group => group.Spec.Render(),
                _ => throw new InvalidOperationException($"Unsupported syntax item: {item.GetType().Name}"),
            });
        }
        if (IncludeJson) parts.Add("[--json]");
        return string.Join(' ', parts);
    }

    /// <summary>Declares a single-value option (<c>--name &lt;placeholder&gt;</c>).</summary>
    public static CliSyntaxItem Opt(string name, string placeholder, bool required = false, IReadOnlyList<string>? aliases = null) =>
        new CliSyntaxItem.Option(new CliOptionSpec(name, CliOptionKind.Value, required, placeholder, aliases));

    /// <summary>Declares a boolean flag option (<c>--name</c>).</summary>
    public static CliSyntaxItem Flag(string name, bool required = false, bool acceptsExplicitBool = false, IReadOnlyList<string>? aliases = null) =>
        new CliSyntaxItem.Option(new CliOptionSpec(name, CliOptionKind.Flag, required, AcceptsExplicitBool: acceptsExplicitBool, Aliases: aliases));

    /// <summary>Declares a flag that optionally takes a value (<c>--name [&lt;placeholder&gt;]</c>).</summary>
    public static CliSyntaxItem OptValue(string name, string placeholder, bool required = false, IReadOnlyList<string>? aliases = null) =>
        new CliSyntaxItem.Option(new CliOptionSpec(name, CliOptionKind.OptionalValue, required, placeholder, aliases));

    /// <summary>Declares a repeatable value option (<c>--name &lt;placeholder&gt;</c>).</summary>
    public static CliSyntaxItem Repeatable(string name, string placeholder, bool required = false, IReadOnlyList<string>? aliases = null) =>
        new CliSyntaxItem.Option(new CliOptionSpec(name, CliOptionKind.RepeatableValue, required, placeholder, aliases));

    /// <summary>Declares a positional argument.</summary>
    public static CliSyntaxItem Pos(string placeholder, bool required = true, bool variadic = false) =>
        new CliSyntaxItem.Positional(new CliPositionalSpec(placeholder, required, variadic));

    /// <summary>Declares a group of options rendered together.</summary>
    public static CliSyntaxItem Group(bool required, bool allOrNone, params CliOptionSpec[] options) =>
        new CliSyntaxItem.Group(new CliOptionGroup(options, required, allOrNone));

    /// <summary>Declares a mutually exclusive group of options rendered with <c>|</c>.</summary>
    public static CliSyntaxItem OneOf(bool required, params CliOptionSpec[] options) =>
        new CliSyntaxItem.Group(new CliOptionGroup(options, required, OneOf: true));

    /// <summary>Declares a gate option followed by nested optional child options.</summary>
    public static CliSyntaxItem Nested(bool required, params CliOptionSpec[] options) =>
        options.Length == 0
            ? throw new ArgumentException("A nested option group requires a gate option.", nameof(options))
            : new CliSyntaxItem.Group(new CliOptionGroup(options, required, Nested: true));
}
