using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Commands;

/// <summary>What an id-valued intent field means, which decides whether the engine treats it as a link.</summary>
internal enum IdRole
{
    /// <summary>Names an existing object the change reads or points at.</summary>
    Reference,

    /// <summary>Names the existing object the change edits.</summary>
    Target,

    /// <summary>Carries an id that identifies nothing in the project, such as a new entity's chosen id.</summary>
    Opaque,
}

/// <summary>The kind of value an intent field carries.</summary>
internal enum IntentFieldKind
{
    /// <summary>One id string.</summary>
    Id,

    /// <summary>An array of id strings.</summary>
    Ids,

    /// <summary>One string.</summary>
    Text,

    /// <summary>A boolean.</summary>
    Flag,

    /// <summary>One string out of a fixed set.</summary>
    Choice,

    /// <summary>A number.</summary>
    Number,

    /// <summary>An integer.</summary>
    Integer,

    /// <summary>An object, or an array of objects, with its own shape.</summary>
    Nested,
}

/// <summary>One property an authored intent may carry.</summary>
/// <param name="Name">The camelCase wire name.</param>
/// <param name="Kind">The kind of value.</param>
/// <param name="Required">Whether the schema lists the field as required.</param>
/// <param name="Role">For id fields, what the id means.</param>
/// <param name="Values">For a choice, the accepted strings.</param>
/// <param name="Shape">For a nested field, the shape of each object.</param>
/// <param name="Many">For a nested field, whether the value is an array of objects.</param>
/// <param name="Nullable">
/// For an id, text or number field, whether JSON null is a meaningful value, such as "no class".
/// </param>
/// <param name="TrueOnly">For a flag, whether only true is meaningful.</param>
/// <param name="InSchema">
/// Whether the advertised JSON Schema lists the field. False preserves parser acceptance for an optional field
/// that existing MCP tool schemas intentionally omit.
/// </param>
/// <param name="DescribeInSchema">
/// Whether the advertised JSON Schema attaches a description to this field. False keeps Help documentation while
/// matching existing MCP tool schemas that leave a container property undescribed.
/// </param>
/// <param name="NestedArray">For a nested array field, whether the value is an array of arrays of objects.</param>
/// <param name="Min">For an integer field, the inclusive minimum.</param>
/// <param name="Max">For an integer field, the inclusive maximum.</param>
/// <param name="MinItems">For an array field, the minimum item count.</param>
/// <param name="MaxItems">For an array field, the maximum item count.</param>
/// <param name="AllowStringArrayItem">
/// For a nested array field, whether each item may also be an array of strings (emitting JSON Schema <c>oneOf</c>).
/// </param>
internal sealed record IntentField(
    string Name,
    IntentFieldKind Kind,
    bool Required,
    IdRole Role,
    IReadOnlyList<string>? Values,
    IntentShape? Shape,
    bool Many,
    bool Nullable = false,
    bool TrueOnly = false,
    bool InSchema = true,
    bool DescribeInSchema = true,
    bool NestedArray = false,
    int? Min = null,
    int? Max = null,
    int? MinItems = null,
    int? MaxItems = null,
    bool AllowStringArrayItem = false)
{
    /// <summary>Keeps the field accepted by <see cref="IntentShape.RequireClosed(JsonElement, string)"/> and link tracking, but omits it from JSON Schema.</summary>
    public IntentField OmitFromSchema() => this with { InSchema = false };

    /// <summary>Keeps the field documented in Help, but omits its description from the advertised JSON Schema.</summary>
    public IntentField WithoutSchemaDescription() => this with { DescribeInSchema = false };

    /// <summary>Sets the advertised JSON Schema <c>minItems</c> bound on an array field.</summary>
    public IntentField WithMinItems(int count) => this with { MinItems = count };

    /// <summary>Sets the advertised JSON Schema <c>maxItems</c> bound on an array field.</summary>
    public IntentField WithMaxItems(int count) => this with { MaxItems = count };
}

/// <summary>Builders for the fields of an <see cref="IntentShape"/>.</summary>
internal static class Field
{
    /// <summary>One id string, or JSON null when <paramref name="nullable"/> says null means "none".</summary>
    public static IntentField Id(
        string name, IdRole role = IdRole.Reference, bool required = false, bool nullable = false) =>
        new(name, IntentFieldKind.Id, required, role, null, null, false, nullable);

    /// <summary>An array of id strings.</summary>
    public static IntentField Ids(string name, IdRole role = IdRole.Reference, bool required = false) =>
        new(name, IntentFieldKind.Ids, required, role, null, null, false);

    /// <summary>One string, or JSON null when <paramref name="nullable"/> says null means "none".</summary>
    public static IntentField Text(string name, bool required = false, bool nullable = false) =>
        new(name, IntentFieldKind.Text, required, IdRole.Opaque, null, null, false, nullable);

    /// <summary>A boolean.</summary>
    public static IntentField Flag(string name, bool required = false, bool trueOnly = false) =>
        new(name, IntentFieldKind.Flag, required, IdRole.Opaque, null, null, false, TrueOnly: trueOnly);

    /// <summary>A number, or JSON null when <paramref name="nullable"/> says null means "none".</summary>
    public static IntentField Number(string name, bool required = false, bool nullable = false) =>
        new(name, IntentFieldKind.Number, required, IdRole.Opaque, null, null, false, nullable);

    /// <summary>An integer, optionally bounded inclusively by <paramref name="min"/> and <paramref name="max"/>.</summary>
    public static IntentField Integer(string name, int? min = null, int? max = null, bool required = false) =>
        new(name, IntentFieldKind.Integer, required, IdRole.Opaque, null, null, false, Min: min, Max: max);

    /// <summary>One string out of <paramref name="values"/>.</summary>
    public static IntentField Choice(string name, IReadOnlyList<string> values, bool required = false) =>
        new(name, IntentFieldKind.Choice, required, IdRole.Opaque, values, null, false);

    /// <summary>An object of <paramref name="shape"/>, or an array of them when <paramref name="many"/> is set.</summary>
    public static IntentField Nested(string name, IntentShape shape, bool required = false, bool many = false) =>
        new(name, IntentFieldKind.Nested, required, IdRole.Opaque, null, shape, many);

    /// <summary>An array of arrays of objects matching <paramref name="shape"/>.</summary>
    public static IntentField NestedGroups(string name, IntentShape shape, bool required = false) =>
        new(name, IntentFieldKind.Nested, required, IdRole.Opaque, null, shape, true, NestedArray: true);

    /// <summary>An array whose items are either an array of strings or an object matching <paramref name="shape"/>.</summary>
    public static IntentField StringArrayOrNested(string name, IntentShape shape, bool required = false) =>
        new(name, IntentFieldKind.Nested, required, IdRole.Opaque, null, shape, true, AllowStringArrayItem: true);
}

/// <summary>
/// The closed set of properties an authored intent may carry, with what each one is. One shape decides which
/// properties are allowed, which ids the intent links to, and what schema an AI tool advertises, so the three
/// cannot drift apart. It says nothing about what the values mean; a parser still enforces that.
/// </summary>
internal sealed partial class IntentShape
{
    [GeneratedRegex("^[a-z][a-zA-Z0-9]*$")]
    private static partial Regex CamelCase();

    private readonly Dictionary<string, IntentField> _byName;
    private readonly IReadOnlyList<(string Required, IReadOnlyList<string> Forbidden)> _oneOfBranches;

    private IntentShape(IReadOnlyList<IntentField> fields, IReadOnlyList<IReadOnlyList<string>> groups,
        IReadOnlyList<IReadOnlyList<string>> atMostOneGroups,
        IReadOnlyList<(string Required, IReadOnlyList<string> Forbidden)> oneOfBranches)
    {
        Fields = fields;
        TogetherGroups = groups;
        AtMostOneGroups = atMostOneGroups;
        _oneOfBranches = oneOfBranches;
        _byName = new Dictionary<string, IntentField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!CamelCase().IsMatch(field.Name))
                throw new ArgumentException($"Intent field '{field.Name}' must be camelCase.", nameof(fields));
            if (!_byName.TryAdd(field.Name, field))
                throw new ArgumentException($"Intent field '{field.Name}' is declared twice.", nameof(fields));
            if (!field.InSchema && field.Required)
                throw new ArgumentException(
                    $"Intent field '{field.Name}' cannot be both required and omitted from schema.", nameof(fields));
            if (field.MinItems is < 0 || field.MaxItems is < 0 ||
                (field.MinItems is { } minItems && field.MaxItems is { } maxItems && minItems > maxItems))
                throw new ArgumentException($"Intent field '{field.Name}' has invalid item bounds.", nameof(fields));
        }
        foreach (var group in groups)
            foreach (var name in group)
                if (!_byName.TryGetValue(name, out var member))
                    throw new ArgumentException($"Together names the unknown field '{name}'.", nameof(groups));
                else if (!member.InSchema)
                    throw new ArgumentException($"Together cannot reference schema-omitted field '{name}'.", nameof(groups));
        foreach (var group in atMostOneGroups)
            foreach (var name in group)
                if (!_byName.TryGetValue(name, out var member))
                    throw new ArgumentException($"AtMostOne names the unknown field '{name}'.", nameof(atMostOneGroups));
                else if (!member.InSchema)
                    throw new ArgumentException($"AtMostOne cannot reference schema-omitted field '{name}'.", nameof(atMostOneGroups));
        foreach (var (required, forbidden) in oneOfBranches)
        {
            if (!_byName.TryGetValue(required, out var requiredField))
                throw new ArgumentException($"ExclusiveChoice names the unknown field '{required}'.", nameof(oneOfBranches));
            if (!requiredField.InSchema)
                throw new ArgumentException($"ExclusiveChoice cannot reference schema-omitted field '{required}'.", nameof(oneOfBranches));
            if (forbidden.Count == 0)
                throw new ArgumentException($"ExclusiveChoice branch '{required}' must forbid at least one field.", nameof(oneOfBranches));
            foreach (var name in forbidden)
                if (!_byName.TryGetValue(name, out var forbiddenField))
                    throw new ArgumentException($"ExclusiveChoice names the unknown field '{name}'.", nameof(oneOfBranches));
                else if (!forbiddenField.InSchema)
                    throw new ArgumentException($"ExclusiveChoice cannot reference schema-omitted field '{name}'.", nameof(oneOfBranches));
        }
    }

    /// <summary>The fields, in declaration order.</summary>
    public IReadOnlyList<IntentField> Fields { get; }

    /// <summary>Top-level schema-visible field names whose advertised JSON Schema omits a description.</summary>
    public IReadOnlySet<string> UndescribedSchemaFields =>
        Fields.Where(item => item.InSchema && !item.DescribeInSchema)
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Groups of field names that are given together or not at all.</summary>
    public IReadOnlyList<IReadOnlyList<string>> TogetherGroups { get; }

    /// <summary>Groups in which at most one field may appear.</summary>
    public IReadOnlyList<IReadOnlyList<string>> AtMostOneGroups { get; }

    /// <summary>A shape of exactly these fields.</summary>
    public static IntentShape Of(params IntentField[] fields) => new(fields, [], [], []);

    /// <summary>The same shape, with the named fields required to appear together or not at all.</summary>
    public IntentShape Together(params string[] names) => new(Fields, [.. TogetherGroups, names], AtMostOneGroups, _oneOfBranches);

    /// <summary>The same shape, with the named fields limited to one present field.</summary>
    public IntentShape AtMostOne(params string[] names) => new(Fields, TogetherGroups, [.. AtMostOneGroups, names], _oneOfBranches);

    /// <summary>The same shape, with the advertised JSON Schema constrained to one of the exclusive branches.</summary>
    public IntentShape ExclusiveChoice(params (string Required, string[] Forbidden)[] branches) =>
        new(Fields, TogetherGroups, AtMostOneGroups, [.. _oneOfBranches, .. branches.Select(branch => (branch.Required, (IReadOnlyList<string>)branch.Forbidden))]);

    /// <summary>
    /// Throws <see cref="ContractParseException"/> for a property the shape does not declare, at any depth, and
    /// for a partly given Together group.
    /// Values are not checked here; the parser that follows does that.
    /// </summary>
    public void RequireClosed(JsonElement authored, string composer) => RequireClosed(authored, composer, composer);

    /// <summary>
    /// Rewrites any declared <see cref="IntentFieldKind.Choice"/> string value that matches one of its accepted
    /// values case-insensitively to the declared canonical spelling, recursively. Returns <paramref name="authored"/>
    /// unchanged when no choice value needs rewriting.
    /// </summary>
    public JsonElement NormalizeChoices(JsonElement authored) =>
        NormalizeObject(authored, out var node) ? JsonSerializer.SerializeToElement(node) : authored;

    private bool NormalizeObject(JsonElement authored, out JsonObject? rewritten)
    {
        rewritten = null;
        if (authored.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var field in Fields)
        {
            if (!authored.TryGetProperty(field.Name, out var value))
                continue;
            if (field.Kind == IntentFieldKind.Choice && value.ValueKind == JsonValueKind.String &&
                field.Values is { Count: > 0 } values)
            {
                var raw = value.GetString()!;
                if (values.Contains(raw, StringComparer.Ordinal))
                    continue;
                var matches = values.Where(candidate => string.Equals(candidate, raw, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                    continue;
                rewritten ??= JsonNode.Parse(authored.GetRawText())!.AsObject();
                rewritten[field.Name] = matches[0];
            }
            else if (field.Kind == IntentFieldKind.Nested &&
                     field.Shape!.NormalizeNested(value, field, out var nestedNode))
            {
                rewritten ??= JsonNode.Parse(authored.GetRawText())!.AsObject();
                rewritten[field.Name] = nestedNode;
            }
        }
        return rewritten is not null;
    }

    private bool NormalizeNested(JsonElement value, IntentField field, out JsonNode? rewritten)
    {
        rewritten = null;
        if (field.NestedArray && value.ValueKind == JsonValueKind.Array)
        {
            JsonArray? groups = null;
            var groupIndex = 0;
            foreach (var group in value.EnumerateArray())
            {
                if (group.ValueKind == JsonValueKind.Array)
                {
                    var itemIndex = 0;
                    foreach (var item in group.EnumerateArray())
                    {
                        if (NormalizeObject(item, out var itemNode))
                        {
                            groups ??= JsonNode.Parse(value.GetRawText())!.AsArray();
                            groups[groupIndex]![itemIndex] = itemNode;
                        }
                        itemIndex++;
                    }
                }
                groupIndex++;
            }
            rewritten = groups;
            return groups is not null;
        }
        if (field.Many && value.ValueKind == JsonValueKind.Array)
        {
            JsonArray? items = null;
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && NormalizeObject(item, out var itemNode))
                {
                    items ??= JsonNode.Parse(value.GetRawText())!.AsArray();
                    items[index] = itemNode;
                }
                index++;
            }
            rewritten = items;
            return items is not null;
        }
        if (!field.Many && NormalizeObject(value, out var objNode))
        {
            rewritten = objNode;
            return true;
        }
        return false;
    }

    private void RequireClosed(JsonElement authored, string composer, string path)
    {
        if (authored.ValueKind != JsonValueKind.Object)
            return;
        foreach (var property in authored.EnumerateObject())
            if (!_byName.ContainsKey(property.Name))
                throw new ContractParseException($"'{path}': unknown property '{property.Name}'.");
        foreach (var group in TogetherGroups)
        {
            var present = group.Where(name => authored.TryGetProperty(name, out _)).ToArray();
            if (present.Length != 0 && present.Length != group.Count)
                throw new ContractParseException(
                    $"'{path}': {string.Join(", ", group.Select(name => $"'{name}'"))} go together.");
        }
        foreach (var group in AtMostOneGroups)
        {
            var present = group.Where(name => authored.TryGetProperty(name, out _)).ToArray();
            if (present.Length > 1)
                throw new ContractParseException(
                    $"'{path}': give at most one of {string.Join(", ", group.Select(name => $"'{name}'"))}.");
        }
        foreach (var field in Fields)
        {
            if (field.Kind != IntentFieldKind.Nested || !authored.TryGetProperty(field.Name, out var value))
                continue;
            if (field.NestedArray && value.ValueKind == JsonValueKind.Array)
                foreach (var group in value.EnumerateArray())
                {
                    if (group.ValueKind == JsonValueKind.Array)
                        foreach (var item in group.EnumerateArray())
                            field.Shape!.RequireClosed(item, composer, $"{path}.{field.Name}");
                }
            else if (field.Many && value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray())
                    field.Shape!.RequireClosed(item, composer, $"{path}.{field.Name}");
            else if (!field.Many)
                field.Shape!.RequireClosed(value, composer, $"{path}.{field.Name}");
        }
    }

    /// <summary>
    /// The ids the intent links to: every well-formed id in a Reference or Target field, at any depth. An id
    /// that does not parse is skipped, because the intent's parser reports it with its own message.
    /// </summary>
    public IEnumerable<CanonicalId> References(JsonElement authored)
    {
        if (authored.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (var field in Fields)
        {
            if (!authored.TryGetProperty(field.Name, out var value))
                continue;
            switch (field.Kind)
            {
                case IntentFieldKind.Id when field.Role != IdRole.Opaque:
                    if (value.ValueKind == JsonValueKind.String && CanonicalId.TryParse(value.GetString(), out var id))
                        yield return id;
                    break;
                case IntentFieldKind.Ids when field.Role != IdRole.Opaque && value.ValueKind == JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && CanonicalId.TryParse(item.GetString(), out var each))
                            yield return each;
                    break;
                case IntentFieldKind.Nested:
                    if (field.NestedArray && value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var group in value.EnumerateArray())
                            if (group.ValueKind == JsonValueKind.Array)
                                foreach (var item in group.EnumerateArray())
                                    foreach (var nested in field.Shape!.References(item))
                                        yield return nested;
                        break;
                    }
                    var items = field.Many && value.ValueKind == JsonValueKind.Array
                        ? value.EnumerateArray().ToArray()
                        : [value];
                    foreach (var item in items)
                        foreach (var nested in field.Shape!.References(item))
                            yield return nested;
                    break;
            }
        }
    }

    /// <summary>The JSON Schema an AI tool advertises: closed at every depth, with required fields listed.</summary>
    public JsonObject ToJsonSchema()
    {
        var properties = new JsonObject();
        foreach (var field in Fields.Where(field => field.InSchema))
            properties[field.Name] = FieldSchema(field);
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        var required = Fields.Where(field => field.InSchema && field.Required).Select(field => (JsonNode)field.Name).ToArray();
        if (required.Length > 0)
            schema["required"] = new JsonArray(required);
        if (TogetherGroups.Count > 0)
        {
            var dependent = new JsonObject();
            foreach (var group in TogetherGroups)
                foreach (var name in group)
                    dependent[name] = new JsonArray(group.Where(other => other != name)
                        .Select(other => (JsonNode)other).ToArray());
            schema["dependentRequired"] = dependent;
        }
        if (AtMostOneGroups.Count > 0)
        {
            var exclusions = new JsonArray();
            foreach (var group in AtMostOneGroups)
            {
                for (var left = 0; left < group.Count; left++)
                for (var right = left + 1; right < group.Count; right++)
                    exclusions.Add(new JsonObject
                    {
                        ["not"] = new JsonObject
                        {
                            ["required"] = new JsonArray((JsonNode)group[left], (JsonNode)group[right]),
                        },
                    });
            }
            schema["allOf"] = exclusions;
        }
        if (_oneOfBranches.Count > 0)
        {
            var branches = new JsonArray();
            foreach (var (requiredName, forbidden) in _oneOfBranches)
            {
                JsonObject notClause = forbidden.Count == 1
                    ? new JsonObject { ["required"] = new JsonArray((JsonNode)forbidden[0]) }
                    : new JsonObject
                    {
                        ["anyOf"] = new JsonArray(forbidden.Select(name =>
                            (JsonNode)new JsonObject { ["required"] = new JsonArray((JsonNode)name) }).ToArray()),
                    };
                branches.Add(new JsonObject
                {
                    ["required"] = new JsonArray((JsonNode)requiredName),
                    ["not"] = notClause,
                });
            }
            schema["oneOf"] = branches;
        }
        schema["additionalProperties"] = false;
        return schema;
    }

    private static JsonNode FieldSchema(IntentField field)
    {
        var schema = field.Kind switch
        {
            IntentFieldKind.Id or IntentFieldKind.Text when field.Nullable =>
                new JsonObject { ["type"] = new JsonArray("string", "null") },
            IntentFieldKind.Number when field.Nullable =>
                new JsonObject { ["type"] = new JsonArray("number", "null") },
            IntentFieldKind.Id or IntentFieldKind.Text => new JsonObject { ["type"] = "string" },
            IntentFieldKind.Ids => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            IntentFieldKind.Flag => FlagSchema(field),
            IntentFieldKind.Number => new JsonObject { ["type"] = "number" },
            IntentFieldKind.Integer => IntegerSchema(field),
            IntentFieldKind.Choice => new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray(field.Values!.Select(value => (JsonNode)value).ToArray()),
            },
            _ => field.NestedArray
                ? new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "array", ["items"] = field.Shape!.ToJsonSchema() },
                }
                : field.AllowStringArrayItem
                    ? new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["oneOf"] = new JsonArray(
                                new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                                field.Shape!.ToJsonSchema()),
                        },
                    }
                    : field.Many
                        ? new JsonObject { ["type"] = "array", ["items"] = field.Shape!.ToJsonSchema() }
                        : field.Shape!.ToJsonSchema(),
        };
        if (field.MinItems is { } minItems) schema["minItems"] = minItems;
        if (field.MaxItems is { } maxItems) schema["maxItems"] = maxItems;
        return schema;
    }

    private static JsonObject IntegerSchema(IntentField field)
    {
        var schema = new JsonObject { ["type"] = "integer" };
        if (field.Min is { } min) schema["minimum"] = min;
        if (field.Max is { } max) schema["maximum"] = max;
        return schema;
    }

    private static JsonObject FlagSchema(IntentField field)
    {
        var schema = new JsonObject { ["type"] = "boolean" };
        if (field.TrueOnly) schema["const"] = true;
        return schema;
    }
}
