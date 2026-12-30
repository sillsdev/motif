using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class IntentShapeTests
{
    private static readonly IntentShape Placement = IntentShape.Of(
        Field.Id("after", IdRole.Reference), Field.Text("note"));

    private static readonly IntentShape Shape = IntentShape.Of(
        Field.Id("target", IdRole.Target, required: true),
        Field.Ids("members"),
        Field.Id("chosenId", IdRole.Opaque),
        Field.Text("name", required: true),
        Field.Flag("optional"),
        Field.Choice("kind", ["a", "b"]),
        Field.Nested("placement", Placement),
        Field.Nested("steps", Placement, many: true))
        .Together("name", "optional");

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static string Id(int _) => CanonicalId.Mint().Value;

    [Fact]
    public void RequireClosedAcceptsDeclaredProperties() =>
        Shape.RequireClosed(Json("""{"target":"x","name":"n","optional":true,"placement":{"after":"y"}}"""), "Demo");

    [Fact]
    public void RequireClosedRefusesAnUnknownTopLevelProperty()
    {
        var error = Assert.Throws<ContractParseException>(() =>
            Shape.RequireClosed(Json("""{"target":"x","bogus":1}"""), "Demo"));
        Assert.Equal("'Demo': unknown property 'bogus'.", error.Message);
    }

    [Fact]
    public void RequireClosedRefusesAnUnknownNestedProperty()
    {
        var error = Assert.Throws<ContractParseException>(() =>
            Shape.RequireClosed(Json("""{"placement":{"after":"y","bogus":1}}"""), "Demo"));
        Assert.Equal("'Demo.placement': unknown property 'bogus'.", error.Message);
    }

    [Fact]
    public void RequireClosedRefusesAnUnknownPropertyInsideAnArrayOfNestedObjects()
    {
        var error = Assert.Throws<ContractParseException>(() =>
            Shape.RequireClosed(Json("""{"steps":[{"after":"y"},{"bogus":1}]}"""), "Demo"));
        Assert.Equal("'Demo.steps': unknown property 'bogus'.", error.Message);
    }

    [Fact]
    public void TogetherRefusesAPartlyGivenGroupAndAcceptsAnEmptyOrFullOne()
    {
        var error = Assert.Throws<ContractParseException>(() =>
            Shape.RequireClosed(Json("""{"name":"n"}"""), "Demo"));
        Assert.Equal("'Demo': 'name', 'optional' go together.", error.Message);
        Shape.RequireClosed(Json("""{"target":"x"}"""), "Demo");
        Shape.RequireClosed(Json("""{"name":"n","optional":false}"""), "Demo");
    }

    [Fact]
    public void TogetherNamingAnUnknownFieldIsRefusedAtConstruction() =>
        Assert.Throws<ArgumentException>(() => IntentShape.Of(Field.Text("a")).Together("a", "missing"));

    [Fact]
    public void ReferencesYieldsReferenceAndTargetIdsAtEveryDepthButNotOpaqueOnes()
    {
        var target = Id(1);
        var member = Id(2);
        var chosen = Id(3);
        var after = Id(4);
        var step = Id(5);
        var authored = Json($$"""
            {"target":"{{target}}","members":["{{member}}","not-an-id"],"chosenId":"{{chosen}}",
             "placement":{"after":"{{after}}"},"steps":[{"after":"{{step}}"}]}
            """);
        var found = Shape.References(authored).Select(id => id.Value).ToArray();
        Assert.Equal(new[] { target, member, after, step }, found);
        Assert.DoesNotContain(chosen, found);
    }

    [Fact]
    public void ReferencesSkipsAnUnparsableIdInsteadOfThrowing() =>
        Assert.Empty(Shape.References(Json("""{"target":"nonsense"}""")));

    [Fact]
    public void ToJsonSchemaIsClosedAtEveryDepthAndListsRequiredFields()
    {
        var schema = Shape.ToJsonSchema();
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(new[] { "target", "name" }, schema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        var properties = schema["properties"]!.AsObject();
        Assert.False(properties["placement"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal("array", properties["steps"]!["type"]!.GetValue<string>());
        Assert.False(properties["steps"]!["items"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(new[] { "a", "b" }, properties["kind"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("array", properties["members"]!["type"]!.GetValue<string>());
        Assert.Equal("boolean", properties["optional"]!["type"]!.GetValue<string>());
        Assert.Equal(new[] { "optional" },
            schema["dependentRequired"]!["name"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Theory]
    [InlineData("Target")]
    [InlineData("snake_case")]
    [InlineData("kebab-case")]
    [InlineData("")]
    [InlineData("1abc")]
    public void FieldNamesMustBeCamelCase(string name) =>
        Assert.Throws<ArgumentException>(() => IntentShape.Of(Field.Text(name)));

    [Fact]
    public void FieldNamesMustBeUnique() =>
        Assert.Throws<ArgumentException>(() => IntentShape.Of(Field.Text("a"), Field.Flag("a")));

    [Fact]
    public void OmitFromSchemaKeepsFieldAcceptedAndTrackedWhileOmittingItFromJsonSchema()
    {
        var id = Id(1);
        var shape = IntentShape.Of(Field.Text("name", required: true), Field.Id("hidden").OmitFromSchema());
        shape.RequireClosed(Json($$"""{"name":"n","hidden":"{{id}}"}"""), "Demo");
        Assert.Equal(new[] { id }, shape.References(Json($$"""{"name":"n","hidden":"{{id}}"}""")).Select(x => x.Value));
        var properties = shape.ToJsonSchema()["properties"]!.AsObject();
        Assert.True(properties.ContainsKey("name"));
        Assert.False(properties.ContainsKey("hidden"));
    }

    [Fact]
    public void OmitFromSchemaRefusesRequiredTogetherAndAtMostOneFields()
    {
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Text("a", required: true).OmitFromSchema()));
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Text("a"), Field.Text("b").OmitFromSchema()).Together("a", "b"));
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Text("a"), Field.Text("b").OmitFromSchema()).AtMostOne("a", "b"));
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Text("a"), Field.Text("b").OmitFromSchema()).ExclusiveChoice(("a", ["b"])));
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Text("a").OmitFromSchema(), Field.Text("b")).ExclusiveChoice(("a", ["b"])));
    }

    [Fact]
    public void WithoutSchemaDescriptionRecordsTopLevelOmissionWithoutChangingSchema()
    {
        var shape = IntentShape.Of(
            Field.Text("name"),
            Field.Nested("placement", Placement).WithoutSchemaDescription(),
            Field.Id("hidden").OmitFromSchema().WithoutSchemaDescription());
        Assert.Equal(new[] { "placement" }, shape.UndescribedSchemaFields);
        Assert.True(shape.ToJsonSchema()["properties"]!.AsObject().ContainsKey("placement"));
    }

    [Fact]
    public void IntegerBoundsAndItemBoundsEmitExpectedSchemaKeywords()
    {
        var shape = IntentShape.Of(
            Field.Integer("minimum", min: 0, max: 100),
            Field.Integer("maximum", min: -1, max: 100),
            Field.Nested("items", Placement, many: true).WithMinItems(1).WithMaxItems(8));
        var properties = shape.ToJsonSchema()["properties"]!.AsObject();
        Assert.Equal("integer", properties["minimum"]!["type"]!.GetValue<string>());
        Assert.Equal(0, properties["minimum"]!["minimum"]!.GetValue<int>());
        Assert.Equal(100, properties["minimum"]!["maximum"]!.GetValue<int>());
        Assert.Equal(-1, properties["maximum"]!["minimum"]!.GetValue<int>());
        Assert.Equal(1, properties["items"]!["minItems"]!.GetValue<int>());
        Assert.Equal(8, properties["items"]!["maxItems"]!.GetValue<int>());
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Nested("bad", Placement, many: true).WithMinItems(5).WithMaxItems(2)));
    }

    [Fact]
    public void NestedGroupsValidatesTracksReferencesAndEmitsNestedArraySchema()
    {
        var feature = Id(1);
        var value = Id(2);
        var groupShape = IntentShape.Of(Field.Id("feature", required: true), Field.Id("value", required: true));
        var shape = IntentShape.Of(Field.NestedGroups("regions", groupShape, required: true));
        var authored = Json($$"""{"regions":[[{"feature":"{{feature}}","value":"{{value}}"}]]}""");
        shape.RequireClosed(authored, "Demo");
        Assert.Throws<ContractParseException>(() =>
            shape.RequireClosed(Json("""{"regions":[[{"feature":"x","bogus":1}]]}"""), "Demo"));
        Assert.Equal(new[] { feature, value }, shape.References(authored).Select(id => id.Value));
        var regions = shape.ToJsonSchema()["properties"]!["regions"]!.AsObject();
        Assert.Equal("array", regions["type"]!.GetValue<string>());
        Assert.Equal("array", regions["items"]!["type"]!.GetValue<string>());
        Assert.Equal("object", regions["items"]!["items"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void ExclusiveChoiceEmitsOneOfSchemaAndValidatesArguments()
    {
        var shape = IntentShape.Of(
            Field.Text("output"),
            Field.Text("rightHandSides"),
            Field.Text("left"))
            .ExclusiveChoice(
                ("output", ["rightHandSides"]),
                ("rightHandSides", ["output", "left"]));
        var oneOf = shape.ToJsonSchema()["oneOf"]!.AsArray();
        Assert.Equal(2, oneOf.Count);
        Assert.Equal("output", oneOf[0]!["required"]![0]!.GetValue<string>());
        Assert.Equal("rightHandSides", oneOf[0]!["not"]!["required"]![0]!.GetValue<string>());
        Assert.Equal("rightHandSides", oneOf[1]!["required"]![0]!.GetValue<string>());
        Assert.Equal(2, oneOf[1]!["not"]!["anyOf"]!.AsArray().Count);
        Assert.Throws<ArgumentException>(() =>
            IntentShape.Of(Field.Text("a")).ExclusiveChoice(("a", [])));
    }

    [Fact]
    public void ComposerExposureCliUsageFlowsThroughDescriptor()
    {
        var withOverride = ProposalCommands.ComposerDescriptors.Single(d => d.Verb == "compose-author-lexeme-form");
        Assert.Equal(
            "compose-author-lexeme-form --draft <name> --project <fwdata> --intent '{\"entry\":...,\"morphType\":...,\"ws\":...,\"text\":...}' [--json]",
            withOverride.CliUsage);
        var withoutOverride = ProposalCommands.ComposerDescriptors.Single(d => d.Verb == "compose-author-alternate-form");
        Assert.Null(withoutOverride.CliUsage);
    }

    [Fact]
    public void StringArrayOrNestedEmitsOneOfSchemaAndValidatesObjectItems()
    {
        var itemShape = IntentShape.Of(Field.Text("text", required: true), Field.Ids("notes", IdRole.Opaque));
        var shape = IntentShape.Of(Field.StringArrayOrNested("segments", itemShape, required: true));

        var schema = shape.ToJsonSchema();
        var oneOf = Assert.IsType<JsonArray>(schema["properties"]!["segments"]!["items"]!["oneOf"]);
        Assert.Equal(2, oneOf.Count);
        Assert.Equal("array", oneOf[0]!["type"]!.GetValue<string>());
        Assert.Equal("string", oneOf[0]!["items"]!["type"]!.GetValue<string>());
        Assert.Equal("object", oneOf[1]!["type"]!.GetValue<string>());
        Assert.False(oneOf[1]!["additionalProperties"]!.GetValue<bool>());

        shape.RequireClosed(JsonDocument.Parse("""{"segments":[["a","b"],{"text":"c","notes":["n"]}]}""").RootElement, "T");
        Assert.Throws<ContractParseException>(() =>
            shape.RequireClosed(JsonDocument.Parse("""{"segments":[{"text":"c","extra":1}]}""").RootElement, "T"));
    }

    [Fact]
    public void NormalizeChoicesRewritesMatchedValuesToTheirDeclaredSpellingAtEveryDepth()
    {
        var nested = IntentShape.Of(Field.Choice("side", ["Left", "Right"], required: true));
        var shape = IntentShape.Of(
            Field.Choice("status", ["Active", "Removed"], required: true),
            Field.Nested("single", nested),
            Field.Nested("steps", nested, many: true),
            Field.NestedGroups("groups", nested),
            Field.StringArrayOrNested("items", nested));

        var normalized = shape.NormalizeChoices(JsonDocument.Parse(
            """{"status":"removed","single":{"side":"left"},"steps":[{"side":"left"},{"side":"RIGHT"}],"groups":[[{"side":"LEFT"}]],"items":[["a"],{"side":"right"}]}""").RootElement);

        Assert.Equal("Removed", normalized.GetProperty("status").GetString());
        Assert.Equal("Left", normalized.GetProperty("single").GetProperty("side").GetString());
        Assert.Equal("Left", normalized.GetProperty("steps")[0].GetProperty("side").GetString());
        Assert.Equal("Right", normalized.GetProperty("steps")[1].GetProperty("side").GetString());
        Assert.Equal("Left", normalized.GetProperty("groups")[0][0].GetProperty("side").GetString());
        Assert.Equal("Right", normalized.GetProperty("items")[1].GetProperty("side").GetString());

        var withNull = JsonDocument.Parse("""{"status":null}""").RootElement;
        Assert.Equal(JsonValueKind.Null, shape.NormalizeChoices(withNull).GetProperty("status").ValueKind);

        var unchanged = JsonDocument.Parse("""{"status":"Removed"}""").RootElement;
        Assert.Equal("Removed", shape.NormalizeChoices(unchanged).GetProperty("status").GetString());
    }
}

[Trait("MotifTestLevel", "Unit")]
public sealed class ReplacementRuleTests
{
    private static OperationEnvelope Op(CanonicalId target, string kind) =>
        new(CanonicalId.Mint(), kind, target: target);

    [Fact]
    public void SameTargetMatchesOnlyTheListedKindsOnTheIntentsTarget()
    {
        var target = CanonicalId.Mint();
        var other = CanonicalId.Mint();
        var rule = ReplacementRule.SameTarget(
            MoInflAffMsaSlotsOperationKinds.AddRefSlots, MoInflAffMsaSlotsOperationKinds.RemoveRefSlots);
        var authored = JsonDocument.Parse($$"""{"target":"{{target}}"}""").RootElement;
        Assert.True(rule.Matches(authored, Op(target, MoInflAffMsaSlotsOperationKinds.AddRefSlots)));
        Assert.True(rule.Matches(authored, Op(target, MoInflAffMsaSlotsOperationKinds.RemoveRefSlots)));
        Assert.False(rule.Matches(authored, Op(other, MoInflAffMsaSlotsOperationKinds.AddRefSlots)));
        Assert.False(rule.Matches(authored, Op(target, LexEntryAlternateFormsOperationKinds.MoveAlternateForms)));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"target":5}""")]
    [InlineData("""{"target":"nonsense"}""")]
    public void SameTargetNeverMatchesWithoutAWellFormedTarget(string json) =>
        Assert.False(ReplacementRule.SameTarget(MoInflAffMsaSlotsOperationKinds.AddRefSlots).Matches(
            JsonDocument.Parse(json).RootElement,
            Op(CanonicalId.Mint(), MoInflAffMsaSlotsOperationKinds.AddRefSlots)));
}
