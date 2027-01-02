using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Help;
using SIL.Motif.Mcp.Exposure;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Mcp;

/// <summary>
/// Turns a typed <see cref="Refusal"/> into an MCP tool error a model can act on: the code, the sentence, the
/// facts the refusal was computed from, and a <c>Next:</c> line saying what to do instead. A tool error is a
/// result the model reads and recovers from, not a protocol failure.
/// </summary>
internal static class RefusalMapper
{
    private static readonly HelpCatalog Help = HelpCatalog.Load();
    private static readonly Lazy<ExposurePolicy> DefaultPolicy = new(() => ExposurePolicy.ForExposed(
        MotifMcpServer.Expose(ToolProfile.Builtin)));
    private static readonly Lazy<ExposurePolicy> FullPolicy = new(() => ExposurePolicy.ForExposed(
        MotifMcpServer.Expose(ToolProfile.Load("full"))));

    /// <summary>
    /// The <c>Next:</c> advice for a refusal: the registry's Help sentence naming what is missing, then the next
    /// step rendered for <paramref name="exposed"/>, with <c>{fact}</c> placeholders filled from the refusal's facts.
    /// </summary>
    /// <param name="refusal">The refusal to advise on.</param>
    /// <param name="exposed">The tools the active profile exposes; the built-in profile's when omitted.</param>
    /// <param name="callerArgs">The arguments of the refused call, which a next step may reuse.</param>
    public static string NextFor(Refusal refusal, IReadOnlyList<ExposedTool>? exposed = null, JsonObject? callerArgs = null)
    {
        var policy = exposed is null ? DefaultPolicy.Value : ExposurePolicy.ForExposed(exposed);
        if (refusal.Code == RefusalCodes.DraftOutOfMemory && refusal.Facts.GetValueOrDefault("saved") != "true")
        {
            var budget = refusal.Facts.GetValueOrDefault("budgetMegabytes") ?? "the configured";
            return $"Compose needed more than the memory budget of {budget} MB, and nothing was changed. " +
                "Compose a smaller batch, or ask a person to set MOTIF_MEMORY_BUDGET to a larger size such as 4G and restart the MCP server.";
        }
        var outcomeHelp = RefusalCatalog.OutcomeHelp(refusal);
        var hint = outcomeHelp is not null ? Help.RefusalWhy(outcomeHelp) ?? RefusalCatalog.ReasonHint(refusal.Reason) :
            RefusalCatalog.NextStepFor(refusal) is { } step
            && Help.RefusalWhy(refusal.Code) is { } why
                ? why + RenderStep(step, refusal, policy, callerArgs)
                : RefusalCatalog.ReasonHint(refusal.Reason);
        if (outcomeHelp == "draft-saved-follow-up-failed" && RefusalCatalog.NextStepFor(refusal) is { } savedStep)
            hint += RenderStep(savedStep, refusal, policy, callerArgs);
        foreach (var (key, value) in refusal.Facts) hint = hint.Replace("{" + key + "}", value, StringComparison.Ordinal);
        return hint;
    }

    // A tool only in the full profile gets the CLI verb and the switch; a command no tool reaches is the person's.
    internal static string RenderStep(NextStep step, Refusal refusal, ExposurePolicy policy, JsonObject? callerArgs)
    {
        if (step.Command == NextStep.AskPerson) return string.Empty;
        var caller = (callerArgs ?? []).Where(pair => pair.Value is JsonValue value && value.TryGetValue<string>(out _))
            .ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>(), StringComparer.Ordinal);
        var values = step.Args.Select(pair => (pair.Key, Value: pair.Value.Resolve(refusal.Facts, caller))).ToList();
        if (step.Command == NextStep.RepeatCall)
            return " Repeat this call" + SetClauses(values) + ".";
        if (policy.Resolve(step.Command) is CommandExposure.Tool tool)
            return " Call `" + tool.ToolName + "`" + SetClauses(values, tool.Selector) + ".";
        var verb = step.Command == "query subject" ? "query" : step.Command;
        var positional = step.Command == "query subject" ? "from" : CommandCatalog.Find(step.Command)?.Cli?.PositionalArgument;
        var flags = string.Concat(values.Select(pair => pair.Key == positional
            ? " " + (pair.Value ?? "<" + pair.Key + ">")
            : " --" + pair.Key.Replace('_', '-') + " " + (pair.Value ?? "<" + pair.Key + ">")));
        flags += CommandCatalog.Find(step.Command)?.Cli?.OpenChoices(values.Select(pair => pair.Key).ToArray());
        if (FullPolicy.Value.Resolve(step.Command) is CommandExposure.Tool hidden)
            return " Run `motif " + verb + flags + "`, or restart with `motif mcp --profile full` to call `" +
                hidden.ToolName + "`, which the active profile does not load.";
        return " Ask the person to run `motif " + verb + flags + "`.";
    }

    private static string SetClauses(IReadOnlyList<(string Name, string? Value)> values, ToolSelector? selector = null)
    {
        var given = (selector is null ? [] : new List<string> { selector.Argument + " set to " + selector.Value })
            .Concat(values.Where(pair => pair.Value is not null).Select(pair => pair.Name + " set to " + pair.Value)).ToList();
        return given.Count == 0 ? string.Empty : " with " + string.Join(" and ", given);
    }

    /// <summary>The error text a model reads: code and sentence, then facts, then the <c>Next:</c> line.</summary>
    public static string Text(Refusal refusal, IReadOnlyList<ExposedTool>? exposed = null, JsonObject? callerArgs = null)
    {
        var text = new StringBuilder().Append(refusal.Code).Append(": ").Append(RefusalText.Bound(refusal.Message, RefusalText.TextLimit));
        foreach (var (key, value) in refusal.Facts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            text.Append('\n').Append(key).Append(": ").Append(RefusalText.Bound(value, RefusalText.TextLimit));
        return text.Append("\nNext: ").Append(NextFor(refusal, exposed, callerArgs)).ToString();
    }

    public static CallToolResult ToResult(Refusal refusal, IReadOnlyList<ExposedTool>? exposed = null,
        JsonObject? callerArgs = null)
    {
        var structured = new JsonObject
        {
            ["ok"] = false,
            ["code"] = refusal.Code,
            ["reason"] = refusal.Reason.ToString(),
            ["retrySafe"] = FailureEnvelope.IsRetrySafe(refusal.Reason),
            ["message"] = RefusalText.Bound(refusal.Message),
            ["facts"] = new JsonObject(RefusalText.Bound(refusal.Facts).Select(pair =>
                new KeyValuePair<string, JsonNode?>(pair.Key,
                    RefusalText.JsonDetailKeys.Contains(pair.Key) && TryParseJson(pair.Value) is { } parsed ? parsed : pair.Value))),
            ["next"] = NextFor(refusal, exposed, callerArgs),
        };
        if (refusal.Facts.TryGetValue("jobId", out var jobId) && !string.IsNullOrWhiteSpace(jobId))
            structured["jobId"] = jobId;
        return new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = Text(refusal, exposed, callerArgs) }],
            StructuredContent = JsonSerializer.SerializeToElement(structured),
        };
    }

    private static JsonNode? TryParseJson(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
