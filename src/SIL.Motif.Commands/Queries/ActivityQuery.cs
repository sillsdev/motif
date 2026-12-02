using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>The one field an activity read needs: a call-log file or the folder of them.</summary>
/// <param name="LogPath">A <c>calls-YYYY-MM-DD.jsonl</c> file, or the folder that holds them.</param>
public sealed record ActivityRequest(string LogPath);

/// <summary>The part of one logged tool call that the summary counts.</summary>
/// <param name="Tool">The tool the agent called.</param>
/// <param name="IsError">Whether the call came back as a refusal or error.</param>
/// <param name="Code">The refusal code, or null when the call succeeded.</param>
/// <param name="FollowedNext">
/// Whether the previous call's <c>next</c> advice named this call's tool; arguments are not compared.
/// Null for a session's first call.
/// </param>
/// <param name="Lane">The lane that made the call; <c>unknown</c> when none was recorded.</param>
/// <param name="Session">The session the call belongs to; <c>unknown</c> when none was recorded.</param>
/// <param name="Profile">The MCP profile that served the call; <c>unknown</c> for a CLI call or an old line.</param>
public sealed record ActivityCall(string Tool, bool IsError, string? Code, bool? FollowedNext,
    string Lane = "unknown", string Session = "unknown", string Profile = "unknown");

/// <summary>What an activity log says about how the server served an agent.</summary>
/// <param name="Total">Every call.</param>
/// <param name="Errors">Calls that came back as errors.</param>
/// <param name="ByTool">Calls per tool, in tool-name order.</param>
/// <param name="RefusalsByCode">Calls per refusal code, in code order.</param>
/// <param name="FollowedNext">Calls whose tool the previous call's <c>next</c> named.</param>
/// <param name="IgnoredNext">Calls that used some other tool than the previous call's <c>next</c> named.</param>
/// <param name="ByLane">Calls per lane, in lane order; <c>unknown</c> holds the calls with no lane.</param>
/// <param name="BySession">Calls per session, in session order.</param>
/// <param name="ByProfile">Calls per MCP profile, in profile order; <c>unknown</c> holds CLI calls.</param>
/// <param name="NoLane">Calls that carry no lane.</param>
public sealed record ActivitySummary(
    int Total, int Errors, IReadOnlyDictionary<string, int> ByTool, IReadOnlyDictionary<string, int> RefusalsByCode,
    int FollowedNext, int IgnoredNext, IReadOnlyDictionary<string, int> ByLane, IReadOnlyDictionary<string, int> BySession,
    IReadOnlyDictionary<string, int> ByProfile, int NoLane);

/// <summary>
/// Summarises an activity log. The window-free CLI reads a file and the MCP server reads its own memory,
/// and both go through <see cref="Summarize"/> so the two renderings cannot disagree.
/// </summary>
public static class ActivityQuery
{
    /// <summary>Counts calls by tool, errors, refusals by code, and calls that followed or ignored <c>next</c>.</summary>
    public static ActivitySummary Summarize(IEnumerable<ActivityCall> calls)
    {
        var all = calls.ToList();
        return new ActivitySummary(
            all.Count,
            all.Count(call => call.IsError),
            Count(all.Select(call => call.Tool)),
            Count(all.Where(call => call.Code is not null).Select(call => call.Code!)),
            all.Count(call => call.FollowedNext == true),
            all.Count(call => call.FollowedNext == false),
            Count(all.Select(call => call.Lane)),
            Count(all.Select(call => call.Session)),
            Count(all.Select(call => call.Profile)),
            all.Count(call => call.Lane == "unknown"));
    }

    /// <summary>
    /// Reads a call-log day file, or every <c>calls-*.jsonl</c> in a folder; a line that is not a JSON object with a
    /// tool is skipped.
    /// </summary>
    public static CommandOutcome<ActivitySummary> Read(ActivityRequest request)
    {
        var isFolder = Directory.Exists(request.LogPath);
        if (!isFolder && !File.Exists(request.LogPath))
            return CommandOutcome<ActivitySummary>.Refused(new Refusal("activity.log-unreadable", FailureReason.NotFound,
                $"There is no call log at '{Path.GetFileName(request.LogPath)}'. Motif writes one under its worker root in a calls folder.",
                new Dictionary<string, string> { ["logPath"] = request.LogPath }));
        var calls = new List<ActivityCall>();
        try
        {
            var files = isFolder ? Directory.GetFiles(request.LogPath, "calls-*.jsonl").Order().ToArray() : [request.LogPath];
            foreach (var line in files.SelectMany(File.ReadLines).Where(line => line.Length > 0))
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject { } entry && entry["tool"]?.GetValue<string>() is { } tool)
                        calls.Add(new ActivityCall(tool, entry["outcome"]?.GetValue<string>() is not (null or "ok"),
                            entry["code"]?.GetValue<string>(), entry["followedPrev"]?.GetValue<bool>(),
                            Text(entry, "lane"), Text(entry, "session"), Text(entry, "profile")));
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { }
            }
        }
        catch (IOException exception)
        {
            return CommandOutcome<ActivitySummary>.Refused(new Refusal("activity.log-unreadable", FailureReason.NotFound,
                $"The call log at '{Path.GetFileName(request.LogPath)}' could not be read.",
                new Dictionary<string, string> { ["logPath"] = request.LogPath, ["exceptionDetail"] = exception.Message }));
        }
        return CommandOutcome<ActivitySummary>.Success(Summarize(calls));
    }

    private static string Text(JsonObject entry, string name) =>
        entry[name] is JsonValue { } value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : "unknown";

    private static SortedDictionary<string, int> Count(IEnumerable<string> keys) =>
        new(keys.GroupBy(key => key, System.StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count()),
            System.StringComparer.Ordinal);
}
