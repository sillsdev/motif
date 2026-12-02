using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Mcp;

/// <summary>
/// The <c>batch</c> argument of <c>motif_lexicon_find</c>: many small lexicon questions answered from one open of the
/// Baseline, as <c>lexicon find --batch</c> answers them. Each item names the tool's own filters.
/// </summary>
internal static class LexiconFindBatch
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly string[] Reserved = ["project", "batch", "at"];

    /// <summary>The tool with a <c>batch</c> argument that, when given, answers every item instead of one page.</summary>
    internal static AgentTool Wrap(AgentTool tool)
    {
        var schema = tool.InputSchema.DeepClone().AsObject();
        schema["properties"]!.AsObject()["batch"] = Schema.Array(
            "Many lexicon questions answered from one open of the Baseline; give it with at and nothing else. Each item is an " +
            "object of this tool's filters, with the keys of a lexicon find --batch line, such as form-regex, suffix, class or limit. The answer is one object per item, in " +
            "order, holding query and either result or refusal; an item that is not an object or names an unknown filter gets " +
            "its own refusal and the batch goes on.", new JsonObject { ["type"] = "object" });
        return tool with
        {
            InputSchema = schema,
            Run = (context, args, cancellation) => args.Has("batch")
                ? Task.Run(() => Answer(context, args), cancellation)
                : tool.Run(context, args, cancellation),
        };
    }

    private static ToolOutcome Answer(ServerContext context, ToolArgs args)
    {
        var given = args.Copy();
        given.Remove("batch", out var node);
        if (given.Select(pair => pair.Key).Except(Reserved.Select(Schema.Camel)).FirstOrDefault() is { } other)
            throw new ToolArgumentException("tool.invalid-argument",
                $"batch goes with at only; '{Schema.Snake(other)}' belongs inside each item.");
        if (node is not JsonArray items)
            throw new ToolArgumentException("tool.invalid-argument", "Argument 'batch' must be an array of objects.");
        var filters = LexiconFindFilters().Select(name => name.Replace('_', '-')).ToHashSet(StringComparer.Ordinal);
        var slots = new List<LexiconFindCommand.BatchSlot>();
        foreach (var item in items)
        {
            var number = slots.Count + 1;
            if (item is not JsonObject input)
            {
                slots.Add(new(item?.DeepClone() ?? JsonValue.Create("null")!, null,
                    LexiconFindCommand.BadBatchLine(number, "is not a JSON object")));
                continue;
            }
            var unknown = input.Select(pair => pair.Key).Where(name => !filters.Contains(name)).ToArray();
            if (unknown.Length > 0)
            {
                slots.Add(new(input.DeepClone(), null, LexiconFindCommand.BadBatchLine(number,
                    "names unknown filter(s) " + string.Join(", ", unknown))));
                continue;
            }
            var json = Schema.CamelKeys(new JsonObject(input.Select(pair => KeyValuePair.Create(pair.Key.Replace('-', '_'), pair.Value?.DeepClone()))));
            CatalogTools.ToRequestKeys(typeof(LexiconFindRequest), json);
            json["projectPath"] = context.ProjectPath;
            try
            {
                var request = json.Deserialize<LexiconFindRequest>(Json)!;
                slots.Add(new(input.DeepClone(), request, null));
            }
            catch (JsonException)
            {
                slots.Add(new(input.DeepClone(), null, LexiconFindCommand.BadBatchLine(number, "has a malformed filter value")));
            }
        }
        var outcome = LexiconFindCommand.FindBatch(context.ProjectPath, args.Optional("at"), slots);
        return outcome.Succeeded
            ? ToolOutcome.Ok(new JsonArray(outcome.Value!.Select(line => (JsonNode)line).ToArray()))
            : ToolOutcome.Refused(outcome.Refusal!);
    }

    // The filters a batch item may name: the tool's own arguments less the ones that belong to the whole call.
    private static HashSet<string> LexiconFindFilters() => AgentTools.All.Single(tool => tool.Name == "motif_lexicon_find")
        .ArgumentNames.Except(Reserved.Where(name => name != "at")).ToHashSet(StringComparer.Ordinal);
}
