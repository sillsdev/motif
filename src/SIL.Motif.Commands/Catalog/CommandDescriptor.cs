using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Commands.Catalog;

/// <summary>Which user choice makes a command available through Motif's front ends.</summary>
public enum CommandSurface
{
    /// <summary>Shown by released help and dispatched by every front end without an opt-in; an agent reaches it by its class.</summary>
    Released,

    /// <summary>Shown and dispatched only when developer commands are explicitly enabled.</summary>
    Developer,

    /// <summary>
    /// CLI commands for an Autonomous-mode run, shown and dispatched only when the caller declares Autonomous
    /// (<c>MOTIF_AUTONOMOUS=1</c> or <c>--autonomous</c>). An agent reaches them over MCP by class, as Released commands.
    /// </summary>
    Autonomous,
}

/// <summary>
/// What an AI agent may do with a command through the MCP server. A command is classified by what its
/// effect is, not by who usually runs it; <see cref="HumanOnly"/> is only the owner's explicit list
/// (approvals, Apply and store restore, deleting a Proposal, and gate policy), pinned by a test.
/// </summary>
public enum AgentClass
{
    /// <summary>Reads Motif's stored state or the project and changes nothing.</summary>
    Read,

    /// <summary>
    /// Authors or revises a Draft or Proposal, or records a word-type disposition,
    /// all in Motif's own store; nothing reaches the FieldWorks project.
    /// </summary>
    Draft,

    /// <summary>Starts or reads a job or parser run that produces evidence about a Proposal or grammar.</summary>
    Evaluate,

    /// <summary>
    /// Approves, applies or restores, or deletes a Proposal: what the owner reserves to a person. Never registered
    /// as an MCP tool under any profile. Discarding a Draft is not here: an MCP caller may discard its own.
    /// </summary>
    HumanOnly,
}

/// <summary>
/// CLI presentation and routing metadata for a catalogued command: the usage banner section,
/// the CLI verb (or prefix) for global option summaries, the usage lines printed by the CLI and Help,
/// and any wire argument passed positionally on the CLI.
/// </summary>
/// <param name="Section">The usage banner section (<c>Commands</c>, <c>Project</c>, etc.).</param>
/// <param name="Verb">The CLI verb name shown in global-option summaries and usage prefix checks.</param>
/// <param name="UsageLines">The usage lines printed for this command, including citation options.</param>
/// <param name="PositionalArgument">
/// The single wire argument passed positionally on the CLI when rendering a <c>NextStep</c>, or null.
/// </param>
public sealed record CliCommandMetadata(
    string Section,
    string Verb,
    IReadOnlyList<string> UsageLines,
    string? PositionalArgument = null)
{
    /// <summary>
    /// Typed option and positional declaration for this command, or <see langword="null"/> for dynamic composer
    /// commands whose usage lines are generated from <see cref="ComposerCatalog.Descriptors"/>.
    /// </summary>
    public CliCommandSyntax? Syntax { get; init; }

    /// <summary>
    /// The first flag, with its placeholder, of each required choice that <paramref name="given"/> flags leave open,
    /// so that a suggested command line is one the parser accepts.
    /// </summary>
    public string OpenChoices(IReadOnlyCollection<string> given) => string.Concat((Syntax?.Groups ?? [])
        .Where(group => group.OneOf && group.Required && !group.Options.Any(option => given.Contains(option.Name)))
        .Select(group => " " + group.Options[0].RenderCore()));

    /// <summary>Creates metadata whose usage line is rendered directly from <paramref name="syntax"/>.</summary>
    public static CliCommandMetadata FromSyntax(
        string section,
        string verb,
        CliCommandSyntax syntax,
        string? positionalArgument = null) =>
        new(section, verb, new[] { syntax.RenderUsage() }, positionalArgument) { Syntax = syntax };
}

/// <summary>
/// One entry in <see cref="CommandCatalog.All"/>: a catalogued command's stable name and the typed
/// request/response pair its handler carries. Reflection-bearing (<see cref="Type"/>), so this lives
/// beside the handlers in <c>SIL.Motif.Commands</c> rather than in the wire-only Contract assembly
/// (ADR 0018).
/// </summary>
/// <param name="Name">The command's literal CLI verb, or its space-separated nested form.</param>
/// <param name="RequestType">The typed request record the handler takes.</param>
/// <param name="ResponseType">The typed response record the handler returns on success.</param>
/// <param name="Surface">The user choice required to make the command available.</param>
/// <param name="Agent">Whether, and how, an AI agent may use the command.</param>
public sealed record CommandDescriptor(
    string Name, Type RequestType, Type ResponseType, CommandSurface Surface, AgentClass Agent)
{
    private readonly bool _neverRecapturesBaseline;

    /// <summary>
    /// True when the command never recaptures a missing Baseline: it only reads, or it must not change the store by surprise.
    /// A Read-class command never does; any other command that must not says so here.
    /// </summary>
    [JsonIgnore]
    public bool NeverRecapturesBaseline
    {
        get => Agent == AgentClass.Read || _neverRecapturesBaseline;
        init => _neverRecapturesBaseline = value;
    }

    /// <summary>Whether this command may be registered as an MCP agent tool; defaults to true.</summary>
    [JsonIgnore]
    public bool ExposeAsAgentTool { get; init; } = true;

    /// <summary>
    /// CLI presentation and routing metadata for this command, or <see langword="null"/> when another CLI
    /// command routes to it.
    /// </summary>
    [JsonIgnore]
    public CliCommandMetadata? Cli { get; init; }

    /// <summary>The MCP tool name this command is served under: <c>motif_</c> and the name with runs of other characters as underscores.</summary>
    [JsonIgnore]
    public string AgentToolName => "motif_" +
        System.Text.RegularExpressions.Regex.Replace(Name.Replace("--", ""), "[^a-zA-Z0-9]+", "_").Trim('_');

    /// <summary>Whether this command may be exposed as an MCP tool.</summary>
    public bool IsAgentTool => ExposeAsAgentTool && CommandSurfacePolicy.IsAgentEligible(Surface, Agent);
}
