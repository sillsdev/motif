using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Help;

namespace SIL.Motif.Mcp;

/// <summary>
/// Builds the AI tools and batch intent schemas of composers declared as typed definitions. A definition
/// supplies the verb, shape and exposure; Help supplies the description and every argument's meaning, so adding a
/// composer needs no tool code.
/// </summary>
internal static class ComposerTools
{
    private const string DraftArgument = "draft";
    private static readonly HelpCatalog Help = HelpCatalog.Load();

    /// <summary>The commands these tools serve, which the generic catalog path must not also expose.</summary>
    internal static IReadOnlySet<string> Verbs { get; } =
        ProposalCommands.ComposerDescriptors.Select(composer => composer.Verb).ToHashSet(StringComparer.Ordinal);

    /// <summary>The typed verbs a compose step or a batch entry may name: the one list both tools offer.</summary>
    internal static IEnumerable<string> StepVerbs =>
        ProposalCommands.ComposerDescriptors.Where(composer => composer.InSteps).Select(composer => composer.Verb);

    /// <summary>The description a tool for a typed composer shows: its Help title and description, then its command.</summary>
    internal static string Describe(string verb)
    {
        var composer = ProposalCommands.ComposerDescriptors.Single(candidate => candidate.Verb == verb);
        var entry = Help.Find(HelpEntryKind.Command, verb)
            ?? throw new InvalidOperationException($"Composer '{verb}' needs shared Help text.");
        return entry.Title + ". " + (entry.McpCallout is { } line ? line + " " : string.Empty) + entry.Description + "\nCommand: " + verb + ". " + "Agent class: " + composer.Agent + ".";
    }

    /// <summary>The generated tools that declare no place in the tool list, which therefore follow it.</summary>
    internal static IReadOnlyList<AgentTool> Build()
    {
        CheckReaders(ComposerIntentArguments.ByVerb.Keys);
        return ProposalCommands.ComposerDescriptors
            .Where(composer => composer.HasGeneratedTool && composer.ToolPosition is null)
            .Select(composer => CatalogTools.Prepare(Create(composer))).ToArray();
    }

    /// <summary>Throws when an argument reader names a verb that has no generated tool.</summary>
    internal static void CheckReaders(IEnumerable<string> verbs)
    {
        var served = ProposalCommands.ComposerDescriptors.Where(composer => composer.HasGeneratedTool)
            .Select(composer => composer.Verb).ToHashSet(StringComparer.Ordinal);
        if (verbs.FirstOrDefault(verb => !served.Contains(verb)) is { } unknown)
            throw new InvalidOperationException($"An argument reader names '{unknown}', which has no generated tool.");
    }

    /// <summary>The generated tools whose declared place is from <paramref name="first"/> to before <paramref name="end"/>.</summary>
    internal static IEnumerable<AgentTool> Placed(int first, int end) => InPlaceOrder(ProposalCommands.ComposerDescriptors
        .Where(composer => composer.HasGeneratedTool && composer.ToolPosition >= first && composer.ToolPosition < end))
        .Select(Create);

    /// <summary>The composers by their declared tool position, refusing two that declare the same one.</summary>
    internal static IReadOnlyList<ComposerDescriptor> InPlaceOrder(IEnumerable<ComposerDescriptor> composers)
    {
        var ordered = composers.OrderBy(composer => composer.ToolPosition).ToArray();
        for (var index = 1; index < ordered.Length; index++)
            if (ordered[index].ToolPosition == ordered[index - 1].ToolPosition)
                throw new InvalidOperationException($"'{ordered[index - 1].Verb}' and '{ordered[index].Verb}' " +
                    $"both declare tool position {ordered[index].ToolPosition}.");
        return ordered;
    }

    /// <summary>The closed schema of one batch entry's <c>intent</c> for a typed definition.</summary>
    internal static (string Verb, JsonObject Schema) BatchIntentSchema(ComposerDescriptor composer)
    {
        var shape = composer.Schema();
        var intent = new JsonObject
        {
            ["type"] = "object",
            ["description"] = $"Structured intent for {composer.Verb}.",
            ["properties"] = Described(composer, shape),
            ["additionalProperties"] = false,
        };
        if (shape["required"] is JsonArray required) intent["required"] = required.DeepClone();
        if (shape["allOf"] is JsonArray constraints) intent["allOf"] = constraints.DeepClone();
        if (shape["oneOf"] is JsonArray oneOf) intent["oneOf"] = oneOf.DeepClone();
        return (composer.Verb, intent);
    }

    internal static AgentTool Create(ComposerDescriptor composer)
    {
        var entry = Help.Find(HelpEntryKind.Command, composer.Verb)
            ?? throw new InvalidOperationException($"Composer '{composer.Verb}' needs shared Help text.");
        var shape = SnakeCaseNames(composer.Schema());
        var properties = new JsonObject
        {
            [DraftArgument] = Schema.String(FieldText(composer, entry, DraftArgument)),
        };
        foreach (var (name, schema) in Described(composer, shape, snake: true)) properties[name] = schema?.DeepClone();
        MoveLast(properties, composer.ToolLastArguments, composer.Verb);
        var required = new JsonArray { DraftArgument };
        if (shape["required"] is JsonArray fields)
            foreach (var field in fields) required.Add(field!.DeepClone());
        var inputSchema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required,
            ["additionalProperties"] = false };
        if (shape["allOf"] is JsonArray constraints) inputSchema["allOf"] = constraints.DeepClone();
        if (shape["oneOf"] is JsonArray oneOf) inputSchema["oneOf"] = oneOf.DeepClone();
        foreach (var (path, text) in composer.ToolDescriptions) Property(properties, path)["description"] = text;
        foreach (var name in composer.ToolUnlistedChoices) Property(properties, name).Remove("enum");
        if (composer.ToolPosition is not null) DescribeFirst(inputSchema);
        var description = Describe(composer.Verb) + composer.ToolNotes;
        var verb = composer.Verb;
        var names = composer.FieldNames;
        var intent = ComposerIntentArguments.ByVerb.GetValueOrDefault(verb) ??
            (args => args.IntentJson([.. names]));
        return new AgentTool(composer.ToolName, description, composer.Agent, inputSchema, false, false,
            false, true,
            (context, args, cancellation) => Task.FromResult(SourceAiGuard.Check(args.Required(DraftArgument), verb) is { } needsProposal
                ? ToolOutcome.Refused(needsProposal)
                : ToolOutcome.From(Compose(context, args.Required(DraftArgument), verb, intent(args)),
                    result => composer.ToolNextStep?.Invoke(result.OperationCount) ??
                        "Use createdObjects[].id values in later composer calls; Dry Run and Trial the Draft, then Finalize.")))
        { ComposerVerb = verb };
    }

    // A placed tool states each value's meaning before its limits and choices, as Schema's builders do.
    private static void DescribeFirst(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array) DescribeFirst(item);
        if (node is not JsonObject value) return;
        foreach (var (_, child) in value) DescribeFirst(child);
        if (value["type"] is not JsonValue type || type.GetValue<string>() == "object" ||
            !value.ContainsKey("description")) return;
        var description = value["description"]!.DeepClone();
        value.Remove("description");
        value.Insert(value.IndexOf(value.ContainsKey("items") ? "items" : "type") + 1, "description", description);
    }

    /// <summary>Moves the named properties after the others, in the order named; every name must be a property.</summary>
    internal static void MoveLast(JsonObject properties, IReadOnlyList<string> names, string verb)
    {
        foreach (var name in names)
        {
            if (!properties.TryGetPropertyValue(name, out var schema))
                throw new InvalidOperationException($"'{verb}' lists the unknown argument '{name}' last.");
            properties.Remove(name);
            properties[name] = schema;
        }
    }

    // A step into an array continues in its items.
    private static JsonObject Property(JsonObject properties, string path)
    {
        var names = path.Split('/');
        var node = properties[names[0]]!.AsObject();
        foreach (var name in names.Skip(1))
            node = (node["items"] ?? node)["properties"]![name]!.AsObject();
        return node;
    }

    // A decision's intent may answer a Trial change, which only its own command turns into refusal codes.
    private static CommandOutcome<ComposedOperationsResponse> Compose(ServerContext context, string draft, string verb,
        string intentJson) => verb == "compose-edit-analysis-decision"
            ? ProposalCommands.ComposeEditAnalysisDecision(new ComposeEditAnalysisDecisionRequest(context.ProjectPath,
                context.ProductVersion, draft, intentJson, Autonomous: true), context.Actor)
            : ProposalCommands.ComposeIntent(new ComposeIntentRequest(context.ProjectPath, context.ProductVersion,
                draft, verb, intentJson, null, Autonomous: true), context.Actor);

    /// <summary>The intent shape with top-level names in snake_case; nested names stay camelCase.</summary>
    internal static JsonObject SnakeCaseNames(JsonObject shape)
    {
        var result = shape.DeepClone().AsObject();
        var properties = new JsonObject();
        foreach (var (name, schema) in shape["properties"]!.AsObject()) properties[Schema.Snake(name)] = schema?.DeepClone();
        result["properties"] = properties;
        if (shape["required"] is JsonArray required)
            result["required"] = new JsonArray(required.Select(name => (JsonNode)Schema.Snake(name!.GetValue<string>())).ToArray());
        if (shape["dependentRequired"] is JsonObject dependent)
        {
            var renamed = new JsonObject();
            foreach (var (name, others) in dependent)
                renamed[Schema.Snake(name)] = new JsonArray(others!.AsArray()
                    .Select(other => (JsonNode)Schema.Snake(other!.GetValue<string>())).ToArray());
            result["dependentRequired"] = renamed;
        }
        if (shape["allOf"] is JsonArray exclusions)
            result["allOf"] = new JsonArray(exclusions.Select(exclusion =>
                (JsonNode)SnakeCaseBranch(exclusion!.AsObject())).ToArray());
        if (shape["oneOf"] is JsonArray oneOf)
            result["oneOf"] = new JsonArray(oneOf.Select(branch =>
                (JsonNode)SnakeCaseBranch(branch!.AsObject())).ToArray());
        return result;
    }

    private static JsonObject SnakeCaseBranch(JsonObject node)
    {
        var copy = node.DeepClone().AsObject();
        if (copy["required"] is JsonArray required)
            copy["required"] = new JsonArray(required.Select(name => (JsonNode)Schema.Snake(name!.GetValue<string>())).ToArray());
        if (copy["not"] is JsonObject not)
            copy["not"] = SnakeCaseBranch(not);
        foreach (var combinator in new[] { "anyOf", "allOf", "oneOf" })
            if (copy[combinator] is JsonArray branches)
                copy[combinator] = new JsonArray(branches.Select(item => (JsonNode)SnakeCaseBranch(item!.AsObject())).ToArray());
        return copy;
    }

    private static JsonObject Described(ComposerDescriptor composer, JsonObject shape, bool snake = false, string prefix = "")
    {
        var entry = Help.Find(HelpEntryKind.Command, composer.Verb)
            ?? throw new InvalidOperationException($"Composer '{composer.Verb}' needs shared Help text.");
        var properties = new JsonObject();
        foreach (var (name, schema) in shape["properties"]!.AsObject())
        {
            var described = schema!.DeepClone().AsObject();
            var key = prefix + (snake ? Schema.Camel(name) : name);
            var omitDescription = prefix.Length == 0 && composer.UndescribedSchemaFields.Contains(key);
            if (!omitDescription && (prefix.Length == 0 || entry.Fields is { } fields && fields.ContainsKey(key)))
            {
                var text = FieldText(composer, entry, key);
                if (snake && prefix.Length == 0)
                    foreach (var field in composer.FieldNames.Where(field => Schema.Snake(field) != field))
                        text = System.Text.RegularExpressions.Regex.Replace(text, $@"\b{field}\b", Schema.Snake(field));
                described["description"] = text;
            }
            if (described["properties"] is JsonObject)
                described["properties"] = Described(composer, described, prefix: key + ".");
            else if (described["items"] is JsonObject items)
            {
                var copy = items.DeepClone().AsObject();
                if (copy["properties"] is JsonObject)
                {
                    copy["properties"] = Described(composer, copy, prefix: key + ".");
                    described["items"] = copy;
                }
                else if (copy["items"] is JsonObject inner && inner["properties"] is JsonObject)
                {
                    if (entry.Fields is { } innerFields && innerFields.ContainsKey(key + ".items"))
                        copy["description"] = FieldText(composer, entry, key + ".items");
                    var innerCopy = inner.DeepClone().AsObject();
                    innerCopy["properties"] = Described(composer, innerCopy, prefix: key + ".");
                    copy["items"] = innerCopy;
                    described["items"] = copy;
                }
                else if (copy["oneOf"] is JsonArray itemOneOf)
                {
                    var updated = new JsonArray();
                    foreach (var branch in itemOneOf)
                    {
                        var branchCopy = branch!.DeepClone().AsObject();
                        if (branchCopy["properties"] is JsonObject)
                            branchCopy["properties"] = Described(composer, branchCopy, prefix: key + ".");
                        else if (branchCopy["type"]?.GetValue<string>() == "array" &&
                                 entry.Fields is { } oneOfFields && oneOfFields.ContainsKey(key + ".items"))
                            branchCopy["description"] = FieldText(composer, entry, key + ".items");
                        updated.Add(branchCopy);
                    }
                    copy["oneOf"] = updated;
                    described["items"] = copy;
                }
                else if (entry.Fields is { } itemFields && itemFields.ContainsKey(key + ".items"))
                {
                    copy["description"] = FieldText(composer, entry, key + ".items");
                    described["items"] = copy;
                }
            }
            properties[name] = described;
        }
        return properties;
    }

    private static string FieldText(ComposerDescriptor composer, HelpEntry entry, string field) =>
        entry.Fields is { } fields && fields.TryGetValue(field, out var text)
            ? text
            : throw new InvalidOperationException($"Help for '{composer.Verb}' does not describe field '{field}'.");
}
