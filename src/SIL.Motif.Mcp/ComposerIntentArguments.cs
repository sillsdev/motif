using System.Text.Json.Nodes;

namespace SIL.Motif.Mcp;

/// <summary>
/// The composers whose tool arguments are checked and normalized before they become an intent: a missing required
/// argument is refused as such, text is trimmed, and blank or false optional values are left out. Every other
/// composer's arguments pass through as given.
/// </summary>
internal static class ComposerIntentArguments
{
    internal static IReadOnlyDictionary<string, Func<ToolArgs, string>> ByVerb { get; } =
        new Dictionary<string, Func<ToolArgs, string>>(StringComparer.Ordinal)
        {
            ["compose-author-lexeme-form"] = LexemeForm,
            ["compose-author-feature-structure"] = FeatureStructure,
            ["compose-author-affix-template"] = AuthorAffixTemplate,
            ["compose-edit-adhoc-prohibition"] = EditAdhocProhibition,
            ["compose-edit-affix-slot"] = EditAffixSlot,
            ["compose-edit-affix-template"] = EditAffixTemplate,
            ["compose-edit-inflectional-affix"] = EditInflectionalAffix,
            ["compose-edit-natural-class"] = EditNaturalClass,
            ["compose-edit-natural-class-features"] = EditNaturalClassFeatures,
        };

    private static string FeatureStructure(ToolArgs args)
    {
        var intent = new JsonObject { ["msa"] = args.Required("msa") };
        if (args.Optional("side") is { } side) intent["side"] = side;
        return intent.ToJsonString();
    }

    private static string LexemeForm(ToolArgs args)
    {
        var intent = new JsonObject
        {
            ["entry"] = args.Required("entry"),
            ["morphType"] = args.Required("morph_type"),
            ["ws"] = args.Required("ws"),
            ["text"] = args.Required("text"),
        };
        if (args.List("environments").Count > 0) intent["environments"] = Array(args.List("environments"));
        if (args.Flag("is_abstract")) intent["isAbstract"] = true;
        if (args.Optional("sense") is { } sense)
        {
            intent["sense"] = sense;
            intent["glossWs"] = args.Optional("gloss_ws");
            intent["glossText"] = args.Optional("gloss_text");
        }
        return intent.ToJsonString();
    }

    private static string EditAdhocProhibition(ToolArgs args)
    {
        var intent = new JsonObject { ["target"] = args.Required("target") };
        if (args.OptionalBoolean("expected_disabled") is { } expectedDisabled) intent["expectedDisabled"] = expectedDisabled;
        if (args.OptionalBoolean("disabled") is { } disabled) intent["disabled"] = disabled;
        if (args.Optional("expected_adjacency") is { } expectedAdjacency) intent["expectedAdjacency"] = expectedAdjacency;
        if (args.Optional("adjacency") is { } adjacency) intent["adjacency"] = adjacency;
        return intent.ToJsonString();
    }

    private static string EditAffixSlot(ToolArgs args)
    {
        var intent = new JsonObject { ["target"] = args.Required("target") };
        if (args.OptionalBoolean("expected_optional") is { } expectedOptional) intent["expectedOptional"] = expectedOptional;
        if (args.OptionalBoolean("optional") is { } optional) intent["optional"] = optional;
        foreach (var field in new[] { "writingSystem", "name" })
            if (args.Optional(Schema.Snake(field)) is { } text) intent[field] = text;
        if (args.OptionalExact("expected_name") is { } expectedName) intent["expectedName"] = expectedName;
        return intent.ToJsonString();
    }

    private static string EditAffixTemplate(ToolArgs args)
    {
        var intent = new JsonObject { ["target"] = args.Required("target") };
        foreach (var field in new[] { "expectedPrefixSlots", "prefixSlots", "expectedSuffixSlots", "suffixSlots" })
        {
            var snake = Schema.Snake(field);
            if (args.Has(snake)) intent[field] = Array(args.List(snake));
        }
        foreach (var field in new[] { "writingSystem", "name" })
            if (args.Optional(Schema.Snake(field)) is { } text) intent[field] = text;
        if (args.OptionalExact("expected_name") is { } expectedName) intent["expectedName"] = expectedName;
        return intent.ToJsonString();
    }

    private static string AuthorAffixTemplate(ToolArgs args) => new JsonObject
    {
        ["category"] = args.Required("category"),
        ["name"] = args.Required("name"),
        ["ws"] = args.Required("ws"),
        ["prefixSlots"] = Array(args.RequiredList("prefix_slots")),
        ["suffixSlots"] = Array(args.RequiredList("suffix_slots")),
        ["final"] = args.RequiredBoolean("final"),
    }.ToJsonString();

    private static string EditInflectionalAffix(ToolArgs args) => new JsonObject
    {
        ["target"] = args.Required("target"),
        ["expectedSlots"] = Array(args.RequiredList("expected_slots")),
        ["slots"] = Array(args.RequiredList("slots")),
    }.ToJsonString();

    private static string EditNaturalClass(ToolArgs args)
    {
        var intent = new JsonObject { ["target"] = args.Required("target") };
        foreach (var field in new[] { "expectedMembers", "members" })
        {
            var snake = Schema.Snake(field);
            if (args.Has(snake)) intent[field] = Array(args.List(snake));
        }
        CopyNaturalClassRename(args, intent);
        return intent.ToJsonString();
    }

    private static string EditNaturalClassFeatures(ToolArgs args)
    {
        var intent = new JsonObject { ["target"] = args.Required("target") };
        if (args.Has("set")) intent["set"] = args.RawNode("set")?.DeepClone();
        if (args.Has("clear")) intent["clear"] = Array(args.List("clear"));
        CopyNaturalClassRename(args, intent);
        return intent.ToJsonString();
    }

    private static void CopyNaturalClassRename(ToolArgs args, JsonObject intent)
    {
        foreach (var field in new[] { "writingSystem", "name", "abbreviation" })
            if (args.Optional(Schema.Snake(field)) is { } text) intent[field] = text;
        foreach (var field in new[] { "expectedName", "expectedAbbreviation" })
            if (args.OptionalExact(Schema.Snake(field)) is { } exact) intent[field] = exact;
    }

    private static JsonArray Array(IReadOnlyList<string> values) =>
        new(values.Select(value => (JsonNode)value).ToArray());
}
