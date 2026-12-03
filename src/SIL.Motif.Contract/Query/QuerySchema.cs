using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Query.Phon;

namespace SIL.Motif.Contract.Query;

/// <summary>The JSON Schema of <c>motif.query.v2</c>, generated from <see cref="QueryDocument"/> and the op and source lists.</summary>
public static class QuerySchema
{
    /// <summary>The schema's <c>$id</c>.</summary>
    public const string Id = "https://motif.sil.org/schemas/query.schema.json";

    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        ["version"] = "The query language version.",
        ["from"] = "The source the rows come from.",
        ["where"] = "The row filter; omit to select every row.",
        ["side"] = "Read the forms source as of the Baseline (baseline) or a Proposal's Trial copy (a Proposal id) instead of the latest Trial.",
        ["sides"] = "both returns the Baseline and the Proposal named by side, side by side.",
        ["sort"] = "Order of an as-of run's rows; one key.",
        ["limit"] = "The most rows, groups or ids returned.",
        ["group"] = "Columns to group by.",
        ["minCount"] = "The fewest rows a group needs.",
        ["examples"] = "The most examples per group.",
        ["ids"] = "Return canonical ids.",
        ["rawLetters"] = "Use characters instead of the project's graphemes.",
        ["trial"] = "The Trial id the rows must come from; only the latest Trial has query rows.",
        ["fold"] = "Fold set of the fold column: comma-separated nfc, case, iy~y, o~u, e~i, c~k, from>to or project.",
        ["distinct"] = "A column of which a group needs two different values.",
        ["score"] = "Scorers run over the whole selected universe: tolerance, reliability, control, split, size.",
        ["unit"] = "The unit stem scorers count.",
        ["evidence"] = "Return the one-screen evidence composite for the grouping where or members names.",
        ["members"] = "Row ids that are the deviants of split and size, or the grouping of evidence.",
        ["exceptions"] = "Predicates that mark a universe row an exception for tolerance; all must hold.",
        ["context"] = "Predicates naming the context size weighs; all must hold.",
        ["change"] = "A hypothesised boundary change over the stems source.",
        ["segmentTest"] = "How phon and env test a segment: engine (the default) is rule application's own test, so a literal matches every segment with its feature bundle and a [class] matches the union of its members' features, and the spans are a superset of what a rule rewrites (positions it leaves unchanged and overlapping spans included); identity is exact, a literal naming one segment and a [class] its members. Environment sides are exact under both. Every phon and env result reports the mode it used.",
    };

    private static readonly Dictionary<string, (int Min, int Max)> Ranges = new(StringComparer.Ordinal)
    {
        ["limit"] = (1, int.MaxValue), ["minCount"] = (1, int.MaxValue), ["examples"] = (0, 1000), ["controls"] = (1, 9),
    };

    private static readonly Dictionary<string, string[]> Enums = new(StringComparer.Ordinal)
    {
        ["from"] = [.. QuerySources.All], ["sides"] = ["both"], ["unit"] = ["msa", "stem"], ["at"] = ["final", "initial"],
        ["dir"] = ["asc", "desc"], ["segmentTest"] = [.. PhonSegmentTest.All],
    };

    /// <summary>The schema as indented JSON; stable across runs.</summary>
    public static string Generate()
    {
        var properties = new JsonObject
        {
            ["version"] = new JsonObject { ["const"] = QueryDocument.Version, ["description"] = Descriptions["version"] },
        };
        var required = new JsonArray("version");
        foreach (var property in typeof(QueryDocument).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            var name = CamelCase(property.Name);
            properties[name] = Describe(property.PropertyType, name);
            if (property.GetCustomAttributes().Any(a => a.GetType().Name == "RequiredMemberAttribute")) required.Add(name);
        }
        var columns = new JsonObject();
        foreach (var source in QuerySources.All)
            columns[source] = new JsonArray([.. QuerySources.Columns(source).Select(c => (JsonNode?)new JsonObject { ["name"] = c.Name, ["type"] = c.Type })]);
        var root = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = Id,
            ["title"] = QueryDocument.Version,
            ["description"] = "A Motif query: a source, a boolean where over its columns, and the options motif query takes.",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = required,
            ["properties"] = properties,
            ["$defs"] = Definitions(),
            ["x-columns"] = columns,
            ["x-reserved"] = new JsonArray([.. QueryOps.ReservedKinds.Select(kind => (JsonNode?)kind)]),
        };
        // The indented writer emits Environment.NewLine; pin LF so output is identical on every platform.
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .ReplaceLineEndings("\n") + "\n";
    }

    private static string CamelCase(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static JsonObject Describe(Type type, string name)
    {
        var node = Shape(Nullable.GetUnderlyingType(type) ?? type, name);
        if (Descriptions.TryGetValue(name, out var description)) node["description"] = description;
        return node;
    }

    private static JsonObject Shape(Type type, string name)
    {
        if (type == typeof(QueryExpr)) return new JsonObject { ["$ref"] = "#/$defs/expr" };
        if (type == typeof(string))
        {
            var node = new JsonObject { ["type"] = "string" };
            if (Enums.TryGetValue(name, out var values)) node["enum"] = new JsonArray([.. values.Select(v => (JsonNode?)v)]);
            return node;
        }
        if (type == typeof(bool)) return new JsonObject { ["type"] = "boolean" };
        if (type == typeof(int))
        {
            var node = new JsonObject { ["type"] = "integer" };
            if (Ranges.TryGetValue(name, out var range))
            {
                node["minimum"] = range.Min;
                if (range.Max != int.MaxValue) node["maximum"] = range.Max;
            }
            return node;
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            var item = type.GetGenericArguments()[0];
            if (item == typeof(QueryField)) return new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/field" } };
            return new JsonObject { ["type"] = "array", ["items"] = Shape(item, name) };
        }
        if (type == typeof(QuerySortKey))
            return new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("field"),
                ["properties"] = new JsonObject
                {
                    ["field"] = new JsonObject { ["type"] = "string", ["description"] = "A column, optionally prefixed vs. to read the vs state." },
                    ["dir"] = new JsonObject { ["enum"] = new JsonArray("asc", "desc"), ["default"] = "asc" },
                },
            };
        return Record(type);
    }

    // The change object's parameters are its properties; a gained, at or controls left out take their defaults.
    private static JsonObject Record(Type type)
    {
        var properties = new JsonObject();
        foreach (var parameter in type.GetConstructors().Single().GetParameters())
        {
            var name = CamelCase(parameter.Name!);
            properties[name] = Describe(parameter.ParameterType, name);
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("dropped", "affixes", "wordSets"),
            ["properties"] = properties,
        };
    }

    private static JsonObject Definitions()
    {
        var ops = new JsonArray([.. QueryOps.All.Select(op => (JsonNode?)op)]);
        JsonObject When(string[] names, JsonObject value, bool required)
        {
            var then = new JsonObject { ["properties"] = new JsonObject { ["value"] = value } };
            if (required) then["required"] = new JsonArray("value");
            return new JsonObject
            {
                ["if"] = new JsonObject
                {
                    ["required"] = new JsonArray("op"),
                    ["properties"] = new JsonObject { ["op"] = new JsonObject { ["enum"] = new JsonArray([.. names.Select(n => (JsonNode?)n)]) } },
                },
                ["then"] = then,
            };
        }
        var text = new JsonObject { ["type"] = "string" };
        var list = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 1 };
        var field = new JsonObject
        {
            ["description"] = "A predicate on one column; the op must fit the column's type (x-columns): lt and gt need numeric, has needs set, regex and contains need text or set.",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("field", "op"),
            ["properties"] = new JsonObject
            {
                ["field"] = new JsonObject { ["type"] = "string", ["description"] = "A column of the source." },
                ["op"] = new JsonObject { ["enum"] = ops, ["description"] = "regex is anchored at both ends; contains searches anywhere; both are NonBacktracking and at most 4096 characters." },
                ["value"] = new JsonObject { ["description"] = "A string, an integer (lt, gt), a list of strings (in, nin, has) or a boolean (exists, default true)." },
            },
            ["allOf"] = new JsonArray(
                When([QueryOps.Eq, QueryOps.Ne, QueryOps.Regex, QueryOps.Contains], text, true),
                When([QueryOps.In, QueryOps.Nin, QueryOps.Has], list, true),
                When([QueryOps.Lt, QueryOps.Gt], new JsonObject { ["type"] = "integer" }, true),
                When([QueryOps.Exists], new JsonObject { ["type"] = "boolean" }, false)),
        };
        var expr = new JsonObject
        {
            ["description"] = "One of: and, or, not, a field predicate, phon, env, realizes, only-via, morph or seq.",
            ["oneOf"] = new JsonArray(
                Wrapper("and", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/expr" }, ["minItems"] = 1 }),
                Wrapper("or", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/expr" }, ["minItems"] = 1 }),
                Wrapper("not", new JsonObject { ["$ref"] = "#/$defs/expr" }),
                new JsonObject { ["$ref"] = "#/$defs/field" },
                Wrapper("phon", new JsonObject { ["type"] = "string", ["description"] = PatternSyntax }),
                Wrapper("env", new JsonObject { ["type"] = "string", ["description"] = "target / left _ right: the target pattern must occur between the left and right patterns, either of which may be empty. Each part uses the phon pattern syntax. The match spans the target. " + PatternSyntax }),
                Wrapper("realizes", new JsonObject
                {
                    ["description"] = "A morpheme in any of its surface forms. The tier says where the forms come from: attested reads the stored analyses; possible and generated are named and refused until they are built. The forms compile to a search over surface text, may over-match, and a negation over a set that is not complete is refused. Runs over a corpus with --at.",
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("morpheme", "tier"),
                    ["properties"] = new JsonObject
                    {
                        ["morpheme"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["description"] = "entry:msa, an entry or analysis id, or a form in the lexicon, optionally led by root:, pfx: or sfx:." },
                        ["tier"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. RealizesTiers.All.Select(t => (JsonNode?)t)]) },
                    },
                }),
                Wrapper("only-via", new JsonObject
                {
                    ["description"] = "Words whose every reading uses the morpheme: exactly one of entry, msa or form, a guid. entry needs --project (an analysis belongs to one entry); msa and form read the batch ids. Runs over a corpus with --at; an estimate to confirm with a Trial.",
                    ["type"] = "object",
                    ["minProperties"] = 1,
                    ["maxProperties"] = 1,
                    ["propertyNames"] = new JsonObject { ["enum"] = new JsonArray("entry", "msa", "form") },
                    ["additionalProperties"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
                }),
                Wrapper("morph", new JsonObject
                {
                    ["description"] = "Words with a reading that has the morph: " + MorphItemSyntax,
                    ["type"] = "string",
                    ["minLength"] = 1,
                }),
                Wrapper("seq", new JsonObject
                {
                    ["description"] = "Words with a reading whose morphs match the items in order, each morph used once; gaps are allowed unless adjacent is true. Each item is as for morph. " + MorphItemSyntax,
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("items"),
                    ["properties"] = new JsonObject
                    {
                        ["items"] = new JsonObject { ["type"] = "array", ["minItems"] = 2, ["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 } },
                        ["adjacent"] = new JsonObject { ["type"] = "boolean", ["description"] = "The morphs must be next to each other (default false)." },
                    },
                })),
        };
        return new JsonObject { ["expr"] = expr, ["field"] = field };
    }

    /// <summary>The items of <c>morph</c> and <c>seq</c>.</summary>
    public const string MorphItemSyntax =
        "an item is entry:ID, msa:ID or form:ID (a guid; a bare guid is an analysis or form id), root:FORM, pfx:FORM or sfx:FORM (a form in the project's lexicon, named as realizes names it; needs --project), " +
        "text:SURFACE (the morph's own surface text), root.class:CATEGORY (a stem whose analysis's part of speech, or a category above it, has that name or abbreviation, ignoring case; a stem with no category matches none; needs --project), or a class token such as CAUS or RECP, which matches a morph whose entry gloss, class (stem, derivational, inflectional, affix) or inflection type equals it, ignoring case (needs --project). " +
        "Runs over a corpus with --at.";

    /// <summary>The pattern language of <c>phon</c> and <c>env</c>, as PanGloss's match op reads it.</summary>
    public const string PatternSyntax =
        "Pattern syntax, items separated by spaces: a natural-class token such as C or V (listed by motif query objects --where \"class is natural_class\"); a name with spaces is written in brackets, [Nasal Stop]; " +
        "a feature bundle [+voice -nasal]; an alpha variable [αvoice]; a literal segment /p/ (a bare letter is not a segment); " +
        "( ) groups, ( )* repeats a group, # is a word edge, + is a morpheme boundary. " +
        "The grammar's surface character table segments each word, so a pattern sees the word as the grammar does; a word it cannot segment is reported as unsegmentable and matches nothing, even under not. " +
        "One alpha letter on two different features ([αvoice] _ [αson]) is refused as unsupported_construct (alphaAcrossFeatures). " +
        "Segments are tested as rule application tests them (segmentTest engine, the default): a literal matches every segment with its feature bundle, a [class] the union of its members' features, so the spans are a superset of what a rule rewrites, positions it leaves unchanged and overlapping spans included. segmentTest identity is exact (a literal names one segment, a [class] its members), and then the result says matchMode identity and mayUnderReport, and not over such a pattern warns that absence is not proven. Environment sides are exact under both, as in a rule. Every result reports its segmentTest. " +
        "+ needs words with marked boundaries, which Motif does not send yet, so it is refused on ordinary words as boundary_needs_marked_input.";

    private static JsonObject Wrapper(string key, JsonObject inner, JsonObject? extra = null)
    {
        var properties = new JsonObject { [key] = inner };
        foreach (var (name, value) in extra ?? [])
            properties[name] = value?.DeepClone();
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray(key),
            ["properties"] = properties,
        };
    }
}
