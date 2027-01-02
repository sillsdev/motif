using System.Text.Json;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Composers;

/// <summary>One Answer asked for: a decision on a change or a signature group, or a Promote of the assistant's Agent Approvals.</summary>
/// <param name="Decision">One of <see cref="AnswerDecisions"/>, or null for a Promote.</param>
/// <param name="Change">The change id, or null when a group is named.</param>
/// <param name="Group">The signature group id, or null when a change is named.</param>
/// <param name="Rationale">Why; required when the Answer overturns a person's decision.</param>
/// <param name="Promote">Whether the Answer turns the assistant's Agent Approvals into a person's.</param>
public sealed record AnswerIntent(string? Decision, string? Change, string? Group, string? Rationale, bool Promote);

/// <summary>
/// Parses <c>{ "decision": "approve|disapprove|misspelled", "change": id | "group": id, "rationale": "..." }</c>
/// or <c>{ "promote": true, "change": id | "group": id }</c>. Closed to any other or repeated property.
/// </summary>
public static class AnswerIntentParser
{
    private const string ConstructName = "EditAnalysisDecision answer";

    /// <summary>Whether the authored intent asks for an Answer: it names a change or a group, or promotes.</summary>
    public static bool IsAnswer(JsonElement authored) => authored.ValueKind == JsonValueKind.Object &&
        (authored.TryGetProperty("change", out _) || authored.TryGetProperty("group", out _) || authored.TryGetProperty("promote", out _));

    /// <summary>Reads the Answer asked for.</summary>
    public static AnswerIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "decision", "change", "group", "rationale", "promote");
        var hasChange = authored.TryGetProperty("change", out _);
        var hasGroup = authored.TryGetProperty("group", out _);
        if (hasChange == hasGroup)
            throw new ContractParseException($"'{ConstructName}': name exactly one of 'change' and 'group'.");
        var promote = false;
        if (authored.TryGetProperty("promote", out var flag))
        {
            if (flag.ValueKind != JsonValueKind.True)
                throw new ContractParseException($"'{ConstructName}': 'promote' must be true when given.");
            promote = true;
        }
        var hasDecision = authored.TryGetProperty("decision", out _);
        if (promote == hasDecision)
            throw new ContractParseException($"'{ConstructName}': give a 'decision' or 'promote': true, not both and not neither.");
        var decision = hasDecision ? SoundSystemIntentParsing.Text(authored, "decision") : null;
        if (decision is not null && !AnswerDecisions.All.Contains(decision))
            throw new ContractParseException($"'{ConstructName}': 'decision' must be {string.Join(", ", AnswerDecisions.All)}.");
        return new(decision, hasChange ? SoundSystemIntentParsing.Text(authored, "change") : null,
            hasGroup ? SoundSystemIntentParsing.Text(authored, "group") : null,
            authored.TryGetProperty("rationale", out _) ? SoundSystemIntentParsing.Text(authored, "rationale") : null,
            promote);
    }
}
