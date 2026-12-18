using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Help;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Mcp;

internal static class CatalogTools
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly HelpCatalog Help = HelpCatalog.Load();

    internal static IReadOnlyList<AgentTool> Build(IReadOnlyList<AgentTool> adapters)
    {
        var eligible = CommandCatalog.All.Where(command => command.IsAgentTool && !ComposerTools.Verbs.Contains(command.Name))
            .ToArray();
        var tools = new List<AgentTool>();
        var served = new HashSet<Type>();
        foreach (var adapter in adapters)
        {
            // A tool for a typed composer carries its own description and serves no catalog request.
            if (adapter.Requests.Count == 0 && adapter.Description.Length > 0)
            {
                tools.Add(Prepare(adapter));
                continue;
            }
            var commands = eligible.Where(command => adapter.Requests.Contains(command.RequestType))
                .GroupBy(command => command.RequestType).Select(group => group.First()).ToArray();
            if (adapter.Requests.Count > 0 && commands.Length == 0) continue;
            if (commands.Select(command => command.RequestType).Distinct().Count() != adapter.Requests.Distinct().Count())
                throw new InvalidOperationException($"Tool '{adapter.Name}' mixes eligible and unavailable commands.");
            foreach (var command in commands) served.Add(command.RequestType);
            var description = commands.Length == 0 ? ReadDescription(adapter.Name) : Describe(commands, adapter.FieldNames);
            tools.Add(Prepare(adapter with { Description = description, Requests = commands.Select(c => c.RequestType).Distinct().ToArray() }));
        }
        foreach (var command in eligible.Where(command => !served.Contains(command.RequestType)))
            tools.Add(Prepare(Create(command)));
        return tools;
    }

    internal static AgentTool Prepare(AgentTool tool)
    {
        var schema = tool.InputSchema.DeepClone().AsObject();
        if (tool.NeedsProject && tool.Name is not ("motif_guide" or "motif_list_projects"))
        {
            schema["properties"]!.AsObject()["project"] = Schema.String("Known project name or recorded .fwdata path.");
            schema["required"] ??= new JsonArray();
            schema["required"]!.AsArray().Add("project");
        }
        return tool with { InputSchema = schema };
    }

    internal static string Name(CommandDescriptor command) => command.AgentToolName;

    private static string ReadDescription(string name)
    {
        var entry = Help.Find(HelpEntryKind.Command, name);
        if (entry is null) throw new InvalidOperationException($"Tool '{name}' needs shared Help text.");
        return entry.Title + ". " + GuidePrefix(entry) + entry.Description;
    }

    private static string GuidePrefix(HelpEntry entry) => entry.McpCallout is { } line ? line + " " : string.Empty;

    internal static string Describe(IEnumerable<CommandDescriptor> commands,
        IReadOnlyDictionary<string, string?>? fieldNames = null) => string.Join("\n", commands.Select(command =>
    {
        var entry = Help.Find(HelpEntryKind.Command, command.Name)
            ?? throw new InvalidOperationException($"Command '{command.Name}' needs shared Help text.");
        var fields = command.RequestType.GetProperties().Where(property => !IsContext(property.Name) && !IsInternal(property))
            .Select(property => FieldDoc(command.RequestType, property, fieldNames)).Where(value => value.Length > 0);
        return entry.Title + ". " + GuidePrefix(entry) + entry.Description + "\nCommand: " + command.Name + ". " +
            "Agent class: " + command.Agent + ".\n" + string.Join("\n", fields);
    }));

    private static string FieldDoc(Type type, PropertyInfo property, IReadOnlyDictionary<string, string?>? fieldNames = null)
    {
        var shownAs = property.Name;
        if (fieldNames is not null)
        {
            if (!fieldNames.TryGetValue(property.Name, out var argument)) argument = property.Name;
            if (argument is null) return string.Empty;
            shownAs = argument;
        }
        var text = RequestFieldDescription(type, property);
        return text is null ? string.Empty : shownAs + ": " + text;
    }

    private static string? RequestFieldDescription(Type type, PropertyInfo property)
    {
        var document = FieldDocs.GetOrAdd(type.Assembly, LoadFieldDocs);
        var member = document.Descendants("member").FirstOrDefault(element =>
            (string?)element.Attribute("name") == "T:" + type.FullName);
        var text = member?.Elements("param").FirstOrDefault(element =>
            (string?)element.Attribute("name") == property.Name)?.Value;
        text ??= document.Descendants("member").FirstOrDefault(element =>
            (string?)element.Attribute("name") == "P:" + type.FullName + "." + property.Name)?.Element("summary")?.Value;
        return text is null ? null : Regex.Replace(text.Trim(), @"\s+", " ");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, XDocument> FieldDocs = new();

    internal const string FieldDocsResourcePrefix = "motif-field-docs/";

    private static XDocument LoadFieldDocs(Assembly assembly)
    {
        var name = FieldDocsResourcePrefix + assembly.GetName().Name + ".xml";
        using var stream = typeof(CatalogTools).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Request field docs '{name}' are not embedded in the MCP server.");
        return XDocument.Load(stream);
    }

    // A property typed as a Worker move is lifecycle plumbing, never an argument an agent supplies.
    private static bool IsInternal(PropertyInfo property) => property.PropertyType == typeof(FinalizeMove) ||
        property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always };

    // Arguments named as the CLI flag is, where that differs from the property's snake_case.
    private static readonly Dictionary<Type, IReadOnlyDictionary<string, string?>> CliArguments = new()
    {
        [typeof(HandAnalysisCheckRequest)] = new Dictionary<string, string?> { ["InputJson"] = "input" },
        [typeof(GenerateBatchRequest)] = new Dictionary<string, string?> { ["BatchPath"] = "batch", ["OutPath"] = "out" },
        [typeof(ListHypothesesRequest)] = new Dictionary<string, string?> { ["HypothesisId"] = "id" },
        [typeof(FormsTransduceRequest)] = new Dictionary<string, string?>(),
        [typeof(HypothesisNeighboursRequest)] = new Dictionary<string, string?>(),
        [typeof(HypothesisReportRequest)] = new Dictionary<string, string?>(),
    };

    // JSON documents held as text; the tool takes them inline where the CLI reads a file.
    private static readonly HashSet<(Type, string)> InlineJson =
        [(typeof(HandAnalysisCheckRequest), "InputJson")];

    /// <summary>Renames a call's arguments to the request's own fields: the CLI-flag names back to properties, and an inline document to its text.</summary>
    internal static void ToRequestKeys(Type request, JsonObject json)
    {
        foreach (var property in request.GetProperties())
        {
            var key = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            if (CliArguments.GetValueOrDefault(request)?.GetValueOrDefault(property.Name) is { } named &&
                json.Remove(Schema.Camel(named), out var renamed)) json[key] = renamed;
            if (InlineJson.Contains((request, property.Name)) && json[key] is JsonNode document and not JsonValue)
                json[key] = document.ToJsonString();
        }
    }

    private static IReadOnlyDictionary<string, string?>? CliArgumentNames(Type request) =>
        CliArguments.ContainsKey(request)
            ? request.GetProperties().ToDictionary(property => property.Name,
                property => IsInternal(property) ? null : (string?)ArgumentName(request, property))
            : null;

    internal static string ArgumentName(Type request, PropertyInfo property) =>
        CliArguments.GetValueOrDefault(request)?.GetValueOrDefault(property.Name) ??
        Schema.Snake(JsonNamingPolicy.CamelCase.ConvertName(property.Name));

    private static JsonObject ArgumentSchema(Type request, PropertyInfo property)
    {
        if (!InlineJson.Contains((request, property.Name))) return FieldSchema(property.PropertyType);
        return new JsonObject
        {
            ["description"] = "The JSON document itself, as an object or as text; the CLI reads it from a file.",
            ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject { ["type"] = "object" }),
        };
    }

    private static bool IsContext(string name) => name is "ProjectPath" or "FwDataPath" or "ProductVersion";

    // Pages an agent should get smaller by default than the command's own default.
    private static readonly Dictionary<Type, (int Minimum, int Maximum, int Default)> PageLimits = new()
    {
        [typeof(EvidenceExportRequest)] = (1, 500, 50),
    };

    internal static AgentTool Create(CommandDescriptor command)
    {
        _ = Handler(command);
        var schema = Schema.Object(command.RequestType.GetProperties().Where(property => !IsContext(property.Name) && !IsInternal(property))
            .Select(property => (ArgumentName(command.RequestType, property),
                ArgumentSchema(command.RequestType, property), Required(command.RequestType, property))).ToArray());
        if (command.RequestType.GetProperty("Cursor") is { } cursorProperty &&
            schema["properties"]?["cursor"] is JsonObject cursorSchema &&
            RequestFieldDescription(command.RequestType, cursorProperty) is { } cursorDescription)
            cursorSchema["description"] = cursorDescription;
        if (PageLimits.TryGetValue(command.RequestType, out var page) && schema["properties"]?["limit"] is JsonObject limit)
        {
            limit["minimum"] = page.Minimum;
            limit["maximum"] = page.Maximum;
            limit["default"] = page.Default;
        }
        if (command.RequestType == typeof(GroupRequest))
        {
            var properties = schema["properties"]!.AsObject();
            properties["kind"] = Schema.String("suffix groups words by the stem before an ending; prefix by the stem after a start.",
                WordGrouping.Suffix, WordGrouping.Prefix);
            properties["parse_state"] = Schema.String("Which words to list; the default is all.", WordGrouping.Parsed,
                WordGrouping.Unparsed, WordGrouping.Approved, WordGrouping.All);
            properties["limit"]!["minimum"] = 1;
            properties["limit"]!["maximum"] = WordGrouping.MaxLimit;
            properties["limit"]!["default"] = WordGrouping.DefaultLimit;
            properties["min_stem"]!["minimum"] = 1;
            properties["min_stem"]!["default"] = WordGrouping.DefaultMinStem;
            properties["pattern"]!["maxLength"] = WordGrouping.MaxPatternLength;
        }
        if (command.RequestType == typeof(SourcePassageRequest) || command.RequestType == typeof(ListActiveJobsRequest))
        {
            var properties = schema["properties"]!.AsObject();
            properties["limit"]!["minimum"] = 1;
            properties["limit"]!["maximum"] = ResultPaging.MaxLimit;
            properties["limit"]!["description"] = "Leave it out and the page fills the 8 KB read budget and names the total.";
        }
        if (command.RequestType == typeof(ListDispositionsRequest))
        {
            var properties = schema["properties"]!.AsObject();
            properties["category"] = Schema.String("Only this category; leave out for all.", [.. DispositionCategories.Names]);
            properties["limit"]!["minimum"] = 1;
            properties["limit"]!["maximum"] = WordTypeDispositionCommands.MaxLimit;
            properties["limit"]!["description"] = "Leave it out and the page fills the 8 KB read budget and names the total.";
        }
        if (command.RequestType == typeof(CoverageRequest))
        {
            var properties = schema["properties"]!.AsObject();
            properties["frequency_format"] = Schema.String("The frequency list's shape; a .json file is read as json by default.", [.. CoverageCommands.FrequencyFormats]);
            properties["limit"]!["minimum"] = 1;
            properties["limit"]!["maximum"] = CoverageCommands.MaxLimit;
            properties["limit"]!["description"] = "Leave it out and the answer fits the 8 KB read budget and says how many ranked rows it omitted.";
        }
        if (command.RequestType == typeof(GdrShowRequest))
        {
            var format = Schema.String("json returns rich text runs; fw-md returns the whole record as FieldWorks Markdown.", "json", "fw-md");
            format["default"] = "json";
            schema["properties"]!["format"] = format;
        }
        var tool = new AgentTool(Name(command), Describe([command], CliArgumentNames(command.RequestType)), command.Agent, schema,
            command.Agent == AgentClass.Read, command.Agent == AgentClass.Read, false, true,
            (context, args, cancellation) => Invoke(command, context, args, cancellation))
        {
            Requests = [command.RequestType],
            FieldNames = CliArgumentNames(command.RequestType),
            NeedsProject = command.RequestType.GetProperties().Any(p => p.Name is "ProjectPath" or "FwDataPath"),
            Title = command.Name == "list requests" ? Help.Find(HelpEntryKind.Command, command.Name)?.Title : null,
        };
        return tool;
    }

    private static bool Required(Type type, PropertyInfo property) =>
        new NullabilityInfoContext().Create(property).ReadState != NullabilityState.Nullable && type.GetConstructors()
        .OrderByDescending(constructor => constructor.GetParameters().Length).First().GetParameters()
        .FirstOrDefault(parameter => string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase))
        is { HasDefaultValue: false };

    internal static (string Name, JsonObject Schema, bool Required) RequestArgument<TRequest>(string member,
        string name, JsonSerializerOptions wire)
    {
        var property = typeof(TRequest).GetProperty(member) ?? throw new ArgumentException("Unknown request field.", nameof(member));
        var description = RequestFieldDescription(typeof(TRequest), property) ??
            throw new InvalidOperationException("Missing request documentation for '" + member + "'.");
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var schema = type.IsEnum
            ? Schema.String(description, Enum.GetValues(type).Cast<object>()
                .Select(value => JsonSerializer.SerializeToElement(value, type, wire).GetString()!).ToArray())
            : FieldSchema(type);
        schema["description"] = description;
        return (name, schema, Required(typeof(TRequest), property));
    }

    private static JsonObject FieldSchema(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var variants = type.GetCustomAttributes<JsonDerivedTypeAttribute>().ToArray();
        if (variants.Length > 0)
        {
            var discriminator = type.GetCustomAttribute<JsonPolymorphicAttribute>()?.TypeDiscriminatorPropertyName ?? "$type";
            return new JsonObject { ["oneOf"] = new JsonArray(variants.Select(variant =>
            {
                var schema = FieldSchema(variant.DerivedType);
                schema["properties"]![discriminator] = new JsonObject
                    { ["const"] = JsonSerializer.SerializeToNode(variant.TypeDiscriminator) };
                schema["required"] ??= new JsonArray();
                schema["required"]!.AsArray().Add(discriminator);
                return (JsonNode)schema;
            }).ToArray()) };
        }
        if (type == typeof(TimeSpan) || type == typeof(DateTimeOffset) || type == typeof(DateTime) || type == typeof(Guid))
            return Schema.String("Text in the request field format.");
        if (typeof(System.Text.Json.Nodes.JsonNode).IsAssignableFrom(type)) return new JsonObject { ["type"] = "object" };
        if (type == typeof(string)) return Schema.String("Value for the request field.");
        if (type == typeof(bool)) return Schema.Boolean("Value for the request field.");
        if (type.IsPrimitive) return new JsonObject { ["type"] = type == typeof(double) || type == typeof(float) ? "number" : "integer" };
        if (type.IsEnum) return Schema.String("Declared choice.", Enum.GetNames(type));
        if (type != typeof(string) && type.GetInterfaces().Append(type).Any(candidate => candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
        {
            var element = type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];
            return Schema.Array("Declared items.", FieldSchema(element));
        }
        return Schema.Object(type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Select(p => (JsonNamingPolicy.CamelCase.ConvertName(p.Name), FieldSchema(p.PropertyType), false)).ToArray());
    }

    // An MCP agent's disposition is the Motif assistant's, never a person's.
    private static object AsAssistant(object request) => request switch
    {
        DisposeWordFormsRequest dispose => dispose with { RecordedBy = CorpusWordOpinionAgents.Assistant },
        UndisposeWordFormsRequest undispose => undispose with { RecordedBy = CorpusWordOpinionAgents.Assistant },
        DisposeFromFileRequest file => file with { RecordedBy = CorpusWordOpinionAgents.Assistant },
        _ => request,
    };

    internal static MethodInfo Handler(CommandDescriptor command)
    {
        return typeof(CommandCatalog).Assembly.GetTypes().Where(type => type.IsAbstract && type.IsSealed)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.GetParameters().FirstOrDefault()?.ParameterType == command.RequestType &&
                method.ReturnType.IsGenericType && method.ReturnType.GetGenericArguments()[0] == command.ResponseType &&
                method.GetParameters().Skip(1).All(parameter => parameter.HasDefaultValue || parameter.ParameterType == typeof(Actor)))
            .OrderByDescending(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(Actor)))
            .ThenBy(method => method.GetParameters().Count(parameter => parameter.ParameterType != typeof(Actor))).FirstOrDefault()
            ?? throw new InvalidOperationException($"No typed handler found for '{command.Name}'.");
    }

    internal static async Task<ToolOutcome> Invoke(CommandDescriptor command, ServerContext context, ToolArgs args,
        CancellationToken cancellation)
    {
        var json = args.Copy();
        json.Remove("project");
        var gdrFormat = "json";
        if (command.RequestType == typeof(GdrShowRequest) && json.Remove("format", out var format))
        {
            if (format is not JsonValue choice || !choice.TryGetValue<string>(out var selected) || selected is not ("json" or "fw-md"))
                throw new ToolArgumentException("tool.invalid-argument", "format must be json or fw-md.");
            gdrFormat = selected;
            if (selected == "fw-md" && json.Any(pair => pair.Key is "limit" or "cursor"))
                throw new ToolArgumentException("tool.invalid-argument",
                    "limit and cursor page the json view; format fw-md is the whole record, and out writes it to a file.");
        }
        ToRequestKeys(command.RequestType, json);
        if (PageLimits.TryGetValue(command.RequestType, out var page) && !json.ContainsKey("limit"))
            json["limit"] = page.Default;
        foreach (var property in command.RequestType.GetProperties().Where(p => IsContext(p.Name)))
            json[JsonNamingPolicy.CamelCase.ConvertName(property.Name)] = property.Name == "ProductVersion"
                ? context.ProductVersion : context.ProjectPath;
        foreach (var property in command.RequestType.GetProperties().Where(property => !IsContext(property.Name) &&
                     Required(command.RequestType, property)))
            if (!json.ContainsKey(JsonNamingPolicy.CamelCase.ConvertName(property.Name)))
                throw new ToolArgumentException("tool.missing-argument",
                    $"Argument '{Schema.Snake(JsonNamingPolicy.CamelCase.ConvertName(property.Name))}' is required.");
        object request;
        try { request = json.Deserialize(command.RequestType, Json)!; }
        catch (JsonException exception) { throw new ToolArgumentException("tool.invalid-argument", exception.Message); }
        request = AsAssistant(request);
        var method = Handler(command);
        if (request is GdrShowRequest whole && gdrFormat == "fw-md")
        {
            var read = await Task.Run(() => GdrQuery.ShowMarkdown(whole, Path.GetFileNameWithoutExtension(context.ProjectPath), context.Actor), cancellation);
            return read.Refusal is { } unread ? ToolOutcome.Refused(unread) : ToolOutcome.Ok(JsonValue.Create(read.Value!)!);
        }
        var parameters = method.GetParameters().Select((parameter, index) => index == 0 ? request :
            parameter.ParameterType == typeof(Actor) ? (object?)context.Actor :
            parameter.ParameterType == typeof(CancellationToken) ? cancellation :
            parameter.Name == "parserPath" ? context.ParserPath : parameter.DefaultValue).ToArray();
        var outcome = await Task.Run(() => method.Invoke(null, BindingFlags.DoNotWrapExceptions,
            binder: null, parameters: parameters, culture: null)!, cancellation);
        var refusal = outcome.GetType().GetProperty("Refusal")!.GetValue(outcome) as Refusal;
        if (refusal is not null) return ToolOutcome.Refused(refusal);
        var value = outcome.GetType().GetProperty("Value")!.GetValue(outcome);
        if (value is JobEnqueuedResponse job)
        {
            context.StartRunner();
            return ToolOutcome.Ok(JsonNode.Parse(ProjectionJson.Serialize(job))!, jobId: job.JobId);
        }
        if (value is FindComposerResponse { Mode: "goal" } found)
            return ToolOutcome.Ok(JsonNode.Parse(ProjectionJson.Serialize(value))!, found.Next) with
            {
                FindComposer = new JsonObject
                {
                    ["matched"] = !found.NoMatch,
                    ["nearestSubject"] = found.NearestSubjects?.FirstOrDefault()?.Id,
                },
            };
        if (value is OverviewResponse overview) return ToolOutcome.Ok(OverviewPresentation.Overview(overview));
        return ToolOutcome.Ok(JsonNode.Parse(ProjectionJson.Serialize(value))!);
    }
}
