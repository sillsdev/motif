using SIL.Motif.Commands.Catalog;

namespace SIL.Motif.Commands;

/// <summary>Where and how a composer definition is offered to people and to AI agents.</summary>
/// <param name="Surface">The user choice that makes the composer available.</param>
/// <param name="Agent">What an AI agent may do with the composer.</param>
/// <param name="ToolName">The AI tool's name when it is not the one the naming rule gives.</param>
/// <param name="AgentTool">
/// Whether the composer has a tool of its own. False keeps it step-only: no tool of its own, but still a verb of every
/// MCP compose step and batch entry, as it is of the CLI's compose-batch file. Steps and batches offer every composer
/// an agent may use, so there is no second list.
/// </param>
/// <param name="HandWrittenTool">
/// Whether the composer's own MCP tool is written by hand with another argument shape, so the definition supplies
/// only the schema of a compose or batch step and no generated tool.
/// </param>
/// <param name="ToolText">
/// The generated MCP tool's own wording; null adds no description notes and gives the shared next step.
/// </param>
/// <param name="CliRoute">
/// The CLI command that stages this composer when it has no typed CLI verb of its own, so there is one CLI route; null when the verb is the CLI command.
/// </param>
/// <param name="CliUsage">
/// Optional CLI usage line overriding the shared <c>--intent '&lt;closed intent JSON&gt;'</c> synopsis; null uses the shared line.
/// </param>
internal sealed record ComposerExposure(
    CommandSurface Surface,
    AgentClass Agent = AgentClass.Draft,
    string? ToolName = null,
    bool AgentTool = true,
    bool HandWrittenTool = false,
    string? CliRoute = null,
    string? CliUsage = null,
    ComposerToolText? ToolText = null);

/// <summary>What one composer's MCP tool adds to, or changes from, what its shape and Help give.</summary>
/// <param name="Position">
/// The tool's place in the tool list: below 100 before <c>motif_compose_batch</c>, otherwise after the retirement
/// tools, ascending. A composer without this text follows the whole list.
/// </param>
/// <param name="Next">The next step a successful call names, from the number of operations in the Draft.</param>
/// <param name="Notes">The argument notes that end the tool's description.</param>
/// <param name="Descriptions">Argument descriptions that differ from Help, by schema property path, nested names joined with "/".</param>
/// <param name="UnlistedChoices">Arguments whose choices the tool's schema does not list.</param>
/// <param name="LastArguments">Arguments the tool lists after the others, in this order, instead of in shape order.</param>
internal sealed record ComposerToolText(
    int Position,
    Func<int, string> Next,
    string Notes = ComposerToolText.StandardNotes,
    IReadOnlyDictionary<string, string>? Descriptions = null,
    IReadOnlyList<string>? UnlistedChoices = null,
    IReadOnlyList<string>? LastArguments = null)
{
    internal const string StandardNotes = "\nDraftName: The name of the Draft being authored." +
        "\nIntentJson: The closed semantic intent JSON accepted by this composer.";
}
