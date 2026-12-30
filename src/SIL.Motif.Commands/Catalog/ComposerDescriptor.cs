using System.Text.Json.Nodes;

namespace SIL.Motif.Commands.Catalog;

/// <summary>
/// What a front end needs to offer one typed composer definition: its verb, where it is offered, and its closed
/// intent shape. The definition itself stays internal to the commands assembly.
/// </summary>
public sealed class ComposerDescriptor
{
    private readonly Lazy<IReadOnlyList<string>> _fieldNames;
    private readonly Lazy<IReadOnlySet<string>> _undescribedSchemaFields;
    private readonly Lazy<JsonObject> _schema;

    internal ComposerDescriptor(IComposerDefinition definition)
    {
        var shape = definition.Shape ?? throw new InvalidOperationException(
            $"Composer '{definition.Verb}' is declared as a typed definition without a shape.");
        var exposure = definition.Exposure ?? throw new InvalidOperationException(
            $"Composer '{definition.Verb}' is declared as a typed definition without an exposure.");
        Verb = definition.Verb;
        Composer = definition.Composer;
        Surface = exposure.Surface;
        Agent = exposure.Agent;
        AgentTool = exposure.AgentTool;
        InSteps = CommandSurfacePolicy.IsAgentEligible(exposure.Surface, exposure.Agent);
        HandWrittenTool = exposure.HandWrittenTool;
        CliRoute = exposure.CliRoute;
        CliUsage = exposure.CliUsage;
        ToolPosition = exposure.ToolText?.Position;
        ToolNotes = exposure.ToolText?.Notes ?? string.Empty;
        ToolNextStep = exposure.ToolText?.Next;
        ToolDescriptions = exposure.ToolText?.Descriptions ?? new Dictionary<string, string>();
        ToolUnlistedChoices = exposure.ToolText?.UnlistedChoices ?? [];
        ToolLastArguments = exposure.ToolText?.LastArguments ?? [];
        ToolName = exposure.ToolName ?? ToolNameFor(Verb);
        _fieldNames = new Lazy<IReadOnlyList<string>>(() => shape.Fields.Select(field => field.Name).ToArray());
        _undescribedSchemaFields = new Lazy<IReadOnlySet<string>>(() => shape.UndescribedSchemaFields);
        _schema = new Lazy<JsonObject>(shape.ToJsonSchema);
    }

    internal string Composer { get; }

    /// <summary>The CLI verb, and the <c>verb</c> a batch entry names.</summary>
    public string Verb { get; }

    /// <summary>The user choice that makes the composer available.</summary>
    public CommandSurface Surface { get; }

    /// <summary>What an AI agent may do with the composer.</summary>
    public AgentClass Agent { get; }

    /// <summary>Whether the composer has an AI tool of its own; false keeps it step-only.</summary>
    public bool AgentTool { get; }

    /// <summary>
    /// Whether a step of the MCP compose tool, and an entry of its batch, may name the composer's verb: every composer
    /// an agent may use, as the CLI's compose-batch file accepts every composer.
    /// </summary>
    public bool InSteps { get; }

    /// <summary>Whether the verb is also a typed CLI command; false when another CLI command stages the composer.</summary>
    public bool CliVerb => CliRoute is null;

    /// <summary>The CLI command that stages the composer when its verb is not a CLI command; null otherwise.</summary>
    public string? CliRoute { get; }

    /// <summary>Optional CLI usage line overriding the shared synopsis; null uses the shared line.</summary>
    public string? CliUsage { get; }

    /// <summary>Whether the composer's AI tool is written by hand, so none is generated from its shape.</summary>
    public bool HandWrittenTool { get; }

    /// <summary>The AI tool's place in the tool list; null follows the whole list. Below 100 precedes compose-batch.</summary>
    public int? ToolPosition { get; }

    /// <summary>Argument descriptions of the AI tool that differ from Help, by schema property path, nested names joined with "/".</summary>
    public IReadOnlyDictionary<string, string> ToolDescriptions { get; }

    /// <summary>Arguments whose choices the AI tool's schema does not list.</summary>
    public IReadOnlyList<string> ToolUnlistedChoices { get; }

    /// <summary>Arguments the AI tool lists after the others, in this order.</summary>
    public IReadOnlyList<string> ToolLastArguments { get; }

    /// <summary>The argument notes that end the AI tool's description; empty when it has none.</summary>
    public string ToolNotes { get; }

    /// <summary>The composer's own next step after its AI tool succeeds; null uses the shared one.</summary>
    public Func<int, string>? ToolNextStep { get; }

    /// <summary>The AI tool's name.</summary>
    public string ToolName { get; }

    /// <summary>The top-level intent property names, in declaration order.</summary>
    public IReadOnlyList<string> FieldNames => _fieldNames.Value;

    /// <summary>Top-level schema-visible field names whose advertised JSON Schema omits a description.</summary>
    public IReadOnlySet<string> UndescribedSchemaFields => _undescribedSchemaFields.Value;

    /// <summary>Whether the composer is offered as an AI tool at all.</summary>
    public bool IsAgentTool => AgentTool && CommandSurfacePolicy.IsAgentEligible(Surface, Agent);

    /// <summary>Whether the composer's AI tool is generated from its shape and Help text.</summary>
    public bool HasGeneratedTool => IsAgentTool && !HandWrittenTool;

    internal bool SchemaCreated => _schema.IsValueCreated;

    /// <summary>A fresh copy of the closed JSON Schema of the intent.</summary>
    public JsonObject Schema() => _schema.Value.DeepClone().AsObject();

    /// <summary>
    /// The tool name the verb implies: <c>compose-author-x-y</c> becomes <c>motif_add_x_y</c> and
    /// <c>compose-edit-x-y</c> becomes <c>motif_edit_x_y</c>. Any other verb must name its tool explicitly.
    /// </summary>
    internal static string ToolNameFor(string verb)
    {
        foreach (var (prefix, action) in new[] { ("compose-author-", "add"), ("compose-edit-", "edit") })
            if (verb.StartsWith(prefix, StringComparison.Ordinal))
                return $"motif_{action}_{verb[prefix.Length..].Replace('-', '_')}";
        throw new InvalidOperationException($"Verb '{verb}' needs an explicit tool name in its exposure.");
    }
}
