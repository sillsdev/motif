using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Names a compound rule to create: its kind, optional name, member categories, head and result category, the
/// exception features a stem needs one of to stand as each member, the inflection class the compound takes, how
/// many times an endocentric rule may apply to one word, and the optional inflection features stated for each member.
/// </summary>
public sealed record AuthorCompoundRuleIntent(string Kind, string? Name, CanonicalId Left, CanonicalId Right, bool HeadLast,
    CanonicalId? Result, IReadOnlyList<CanonicalId>? LeftExceptionFeatures = null,
    IReadOnlyList<CanonicalId>? RightExceptionFeatures = null, CanonicalId? ResultInflectionClass = null,
    int? MaxApps = null, IReadOnlyList<InflectionFeatureChoice>? LeftFeatures = null,
    IReadOnlyList<InflectionFeatureChoice>? RightFeatures = null);

/// <summary>Reads a closed author-compound-rule intent; an endocentric rule is right-headed unless head says left.</summary>
public static class AuthorCompoundRuleIntentParser
{
    public static readonly IReadOnlyList<string> Heads = ["left", "right"];

    public static AuthorCompoundRuleIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "AuthorCompoundRule", "kind", "name", "left", "right", "head", "result",
            "leftExceptionFeatures", "rightExceptionFeatures", "resultInflectionClass", "maxApps", "leftFeatures", "rightFeatures");
        var kind = SoundSystemIntentParsing.Text(input, "kind");
        if (kind is not (CompoundRulePayload.Endocentric or CompoundRulePayload.Exocentric))
            throw new ContractParseException("'AuthorCompoundRule': kind must be endocentric or exocentric.");
        var head = input.TryGetProperty("head", out _) ? SoundSystemIntentParsing.Text(input, "head") : null;
        if (head is not null && !Heads.Contains(head))
            throw new ContractParseException("'AuthorCompoundRule': head must be left or right.");
        if (kind == CompoundRulePayload.Exocentric && head is not null)
            throw new ContractParseException("'AuthorCompoundRule': an exocentric rule has no head; leave head out.");
        CanonicalId? result = input.TryGetProperty("result", out _) ? SoundSystemIntentParsing.Id(input, "result") : null;
        if (kind == CompoundRulePayload.Exocentric && result is null)
            throw new ContractParseException("'AuthorCompoundRule': an exocentric rule needs a result category, since neither member heads it.");
        var name = input.TryGetProperty("name", out _) ? SoundSystemIntentParsing.Text(input, "name") : null;
        return new(kind, name, SoundSystemIntentParsing.Id(input, "left"), SoundSystemIntentParsing.Id(input, "right"),
            head != "left", result, FeatureIds(input, "leftExceptionFeatures"), FeatureIds(input, "rightExceptionFeatures"),
            input.TryGetProperty("resultInflectionClass", out _) ? SoundSystemIntentParsing.Id(input, "resultInflectionClass") : null,
            MaxApps(input), MemberFeatures(input, "leftFeatures"), MemberFeatures(input, "rightFeatures"));
    }

    private static InflectionFeatureChoice[]? MemberFeatures(JsonElement input, string name)
    {
        if (!input.TryGetProperty(name, out var array)) return null;
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            throw new ContractParseException($"'AuthorCompoundRule': '{name}' must be a non-empty array of feature and value pairs.");
        var choices = array.EnumerateArray().Select(item =>
        {
            SoundSystemIntentParsing.Object(item, $"AuthorCompoundRule.{name}", "feature", "value");
            return new InflectionFeatureChoice(
                SoundSystemIntentParsing.Id(item, "feature"),
                SoundSystemIntentParsing.Id(item, "value"));
        }).ToArray();
        if (choices.Select(choice => choice.Feature.ToGuid()).Distinct().Count() != choices.Length)
            throw new ContractParseException($"'AuthorCompoundRule': '{name}' must not repeat a feature.");
        return choices;
    }

    private static int? MaxApps(JsonElement input)
    {
        if (!input.TryGetProperty("maxApps", out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : throw new ContractParseException("'AuthorCompoundRule': 'maxApps' must be an integer.");
    }

    private static CanonicalId[]? FeatureIds(JsonElement input, string name)
    {
        if (!input.TryGetProperty(name, out _)) return null;
        var ids = SoundSystemIntentParsing.Ids(input, name, ordered: false);
        return ids.Length == 0
            ? throw new ContractParseException($"'AuthorCompoundRule': '{name}' must name at least one exception feature when present.")
            : ids;
    }
}

/// <summary>Stages the creation of an endocentric or exocentric compound rule, FieldWorks' compounding rule.</summary>
public static class AuthorCompoundRuleComposer
{
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AuthorCompoundRuleIntent intent, Func<CanonicalId>? mintId = null)
    {
        var payload = new CompoundRulePayload(intent.Kind, intent.Name, intent.Left, intent.Right, intent.HeadLast, intent.Result,
            intent.LeftExceptionFeatures, intent.RightExceptionFeatures, intent.ResultInflectionClass,
            intent.LeftFeatures, intent.RightFeatures);
        if (intent.MaxApps is { } count)
        {
            if (intent.Kind == CompoundRulePayload.Exocentric) throw CompoundRuleMaxApps.Exocentric();
            CompoundRuleMaxApps.RequireCount(count);
            if (count != CompoundRuleMaxApps.Default) RequireReadableSettings(cache);
        }
        var categories = CompoundRule.Check(cache, payload);
        var morphData = cache.LangProject.MorphologicalDataOA;
        var mint = mintId ?? (() => CanonicalId.Mint());
        var after = new Dictionary<string, object?>
        {
            ["kind"] = intent.Kind, ["left"] = intent.Left.Value, ["right"] = intent.Right.Value,
        };
        if (intent.Name is not null) after["name"] = intent.Name;
        if (intent.Kind == CompoundRulePayload.Endocentric) after["headLast"] = intent.HeadLast;
        if (intent.Result is { } result) after["result"] = result.Value;
        if (intent.LeftExceptionFeatures is { } left) after["leftExceptionFeatures"] = left.Select(id => id.Value).ToArray();
        if (intent.RightExceptionFeatures is { } right) after["rightExceptionFeatures"] = right.Select(id => id.Value).ToArray();
        if (intent.LeftFeatures is { } leftFeatures)
            after["leftFeatures"] = leftFeatures.Select(choice => new { feature = choice.Feature.Value, value = choice.Value.Value }).ToArray();
        if (intent.RightFeatures is { } rightFeatures)
            after["rightFeatures"] = rightFeatures.Select(choice => new { feature = choice.Feature.Value, value = choice.Value.Value }).ToArray();
        if (intent.ResultInflectionClass is { } resultClass) after["resultInflectionClass"] = resultClass.Value;
        var operationId = mint();
        var ruleId = mint();
        var create = new OperationEnvelope(operationId, CompoundRuleCreateOperationKinds.Create,
            target: CanonicalId.FromGuid(morphData.Guid), entityId: ruleId,
            after: JsonSerializer.SerializeToElement(after),
            rationale: "Compound rule: " + CompoundRule.Describe(payload, categories) + ".");
        if (intent.MaxApps is not { } maxApps || maxApps == CompoundRuleMaxApps.Default) return [create];
        return [create, new(mint(), MoMorphDataCompoundRuleMaxAppsOperationKinds.Set,
            target: CanonicalId.FromGuid(morphData.Guid),
            after: JsonSerializer.SerializeToElement(
                new { rule = CanonicalId.FromGuid(ruleId.ToGuid()).Value, maxApps }),
            rationale: "The new compound rule may apply up to " + maxApps + " times in one word.")];
    }

    // The count is written into these settings, so a broken document is refused here and not at the Dry Run.
    private static void RequireReadableSettings(LcmCache cache)
    {
        try
        {
            AffixMaxAppsParserParameters.RequireRoot(cache.LangProject.MorphologicalDataOA.ParserParameters);
        }
        catch (System.Xml.XmlException error)
        {
            throw BrokenParserSettings.Refusal("AuthorCompoundRule", error);
        }
    }
}
