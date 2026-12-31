using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host;

namespace SIL.Motif.Mcp;

/// <summary>
/// The <c>guide</c> argument of every tool that stages a grammar change: the Grammar Guide sections the call rests on, the
/// MCP form of the CLI's <c>--guide</c>. An agent's change must cite at least one (<c>guide.cite-required</c>).
/// </summary>
internal static class GuideArgument
{
    internal const string Name = "guide";

    internal const string Description =
        "Grammar Guide sections this change rests on, as a comma list of section numbers or canonical ids, such as GDR-62,GDR-61. " +
        "Required: a change an agent stages must cite at least one section that exists (list them with motif_guide_show, leaving id out). " +
        "It is the default for every change the call stages; a compose or compose_batch row's guides replaces it for that row.";

    internal const string OptionalDescription =
        "Grammar Guide sections this change rests on, as a comma list of section numbers or canonical ids, such as GDR-62,GDR-61. " +
        "Optional: this writes only Sources or corpus text, so it needs none; one given is recorded.";

    internal const string RowDescription =
        "Grammar Guide sections this entry rests on, such as [\"GDR-62\",\"GDR-61\"]. They replace the call's guide for this " +
        "entry; leave the field out to use the call's guide. An empty list cites nothing and is refused.";

    /// <summary>Whether <paramref name="tool"/> stages grammar changes, by its composer verb or the catalog commands it serves.</summary>
    internal static bool Stages(AgentTool tool) =>
        tool.CitesGuide || tool.ComposerVerb is { } verb && ProposalCommands.CitesGuideSections(verb) ||
        CommandCatalog.All.Any(command => tool.Requests.Contains(command.RequestType) &&
                                          ProposalCommands.CitesGuideSections(command.Name));

    /// <summary>The tool with a <c>guide</c> argument in its schema when it stages grammar changes.</summary>
    internal static AgentTool Add(AgentTool tool)
    {
        if (!Stages(tool)) return tool;
        var schema = tool.InputSchema.DeepClone().AsObject();
        schema["properties"]!.AsObject()[Name] = Schema.String(
            tool.ComposerVerb is { } verb && !ComposerCatalog.RequiresGuideCitation(verb) ? OptionalDescription : Description);
        return tool with { InputSchema = schema };
    }

    /// <summary>
    /// Makes the call's <c>guide</c> its default citation and returns the arguments without it, so a tool reads only its own.
    /// The result is disposed when the call ends.
    /// </summary>
    internal static IDisposable? Take(AgentTool tool, ref JsonObject args)
    {
        if (!args.TryGetPropertyValue(Name, out var node)) return null;
        if (!tool.ArgumentNames.Contains(Name)) return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) || GuideCitation.ParseList(text).Count == 0)
            throw new ToolArgumentException("tool.invalid-argument",
                "Argument 'guide' is a comma list of Grammar Guide sections, such as GDR-62,GDR-61.");
        var rest = (JsonObject)args.DeepClone();
        rest.Remove(Name);
        args = rest;
        return GuideCitation.Enter(GuideCitation.ParseList(text));
    }
}
