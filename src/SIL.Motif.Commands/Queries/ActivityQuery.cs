using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>The one field an activity read needs: a call-log file or the folder of them.</summary>
/// <param name="LogPath">A <c>calls-YYYY-MM-DD.jsonl</c> file, or the folder that holds them.</param>
/// <param name="Limit">The most list rows to return (the by-tool, refusal, lane, session, profile, surface, lane-tool and repeat-hour tables, then repeats, then never-called verbs and tools), from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record ActivityRequest(string LogPath, int? Limit = null, string? Cursor = null);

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
/// <param name="Surface">The surface that took the call (<c>cli</c>, <c>mcp</c> or <c>window</c>); <c>unknown</c> for an old line.</param>
/// <param name="ArgHash">The logged hash of the call's arguments; null when the line has none.</param>
/// <param name="At">When the call was made; null when the line has no readable time.</param>
/// <param name="Paged">Whether the call carried a paging argument (<c>cursor</c>, <c>page</c> or <c>offset</c>).</param>
public sealed record ActivityCall(string Tool, bool IsError, string? Code, bool? FollowedNext,
    string Lane = "unknown", string Session = "unknown", string Profile = "unknown", string Surface = "unknown",
    string? ArgHash = null, DateTimeOffset? At = null, bool Paged = false);

/// <summary>One lane's use of one tool with the same arguments more than once.</summary>
/// <param name="Lane">The lane that made the calls.</param>
/// <param name="Tool">The tool called.</param>
/// <param name="Calls">Every call of the tool by the lane that logged arguments.</param>
/// <param name="DistinctArguments">How many different argument sets those calls used.</param>
/// <param name="Repeated">Calls that repeated an argument set the lane had already used: <c>Calls - DistinctArguments</c>.</param>
/// <param name="Paged">How many of the calls carried a paging argument, so a loop over pages shows apart from a plain retry.</param>
public sealed record ActivityRepeat(string Lane, string Tool, int Calls, int DistinctArguments, int Repeated, int Paged);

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
/// <param name="BySurface">Calls per surface, in surface order.</param>
/// <param name="ByLaneTool">Calls per tool inside each lane, both in name order.</param>
/// <param name="Repeats">Each lane and tool that repeated an argument set, most repeated first.</param>
/// <param name="RepeatedCalls">All repeated calls; the sum of <see cref="Repeats"/>.</param>
/// <param name="RepeatsByLaneHour">Repeated calls per lane and UTC hour, keyed <c>lane yyyy-MM-ddTHH</c>, in key order.</param>
/// <param name="First">The earliest logged call time; null when no call has a readable time.</param>
/// <param name="Last">The latest logged call time; null when no call has a readable time.</param>
/// <param name="NeverCalledVerbs">Released catalog verbs with no call under their CLI or MCP name; empty when the summary is of a live session.</param>
/// <param name="NeverCalledDefaultTools">Default-profile MCP tools with no call; empty when the summary is of a live session.</param>
public sealed record ActivitySummary(
    int Total, int Errors, IReadOnlyDictionary<string, int> ByTool, IReadOnlyDictionary<string, int> RefusalsByCode,
    int FollowedNext, int IgnoredNext, IReadOnlyDictionary<string, int> ByLane, IReadOnlyDictionary<string, int> BySession,
    IReadOnlyDictionary<string, int> ByProfile, int NoLane, IReadOnlyDictionary<string, int> BySurface,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> ByLaneTool, IReadOnlyList<ActivityRepeat> Repeats,
    int RepeatedCalls, IReadOnlyDictionary<string, int> RepeatsByLaneHour, DateTimeOffset? First, DateTimeOffset? Last,
    IReadOnlyList<string> NeverCalledVerbs, IReadOnlyList<string> NeverCalledDefaultTools)
{
    /// <summary>How many rows the whole summary holds across every list and table; 0 on a summary that was not paged.</summary>
    public int RowTotal { get; init; }

    /// <summary>How many rows each list or table holds whole, by property name, whatever the page shows; empty on a summary that was not paged.</summary>
    public IReadOnlyDictionary<string, int> SectionTotals { get; init; } = new Dictionary<string, int>();

    /// <summary>With a page of one lane whose tool table alone is over the read budget, how many of its tools were left out to fit it, by table name; null when none were.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, int>? NotShown { get; init; }

    /// <summary>With <see cref="NotShown"/>, the read that returns the lane's tools whole; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>This page with each lane's tool table in <see cref="ByLaneTool"/> cut by <paramref name="cut"/>; the page is of one row when this is called.</summary>
    public ActivitySummary Cut(RowCut cut, string nextStep)
    {
        var left = 0;
        var lanes = ByLaneTool.ToDictionary(lane => lane.Key, lane =>
        {
            var kept = lane.Value.OrderByDescending(tool => tool.Value).ThenBy(tool => tool.Key, StringComparer.Ordinal).Take(cut.Keep).OrderBy(tool => tool.Key, StringComparer.Ordinal).ToDictionary(tool => tool.Key, tool => tool.Value);
            left += lane.Value.Count - kept.Count;
            return (IReadOnlyDictionary<string, int>)kept;
        });
        return this with { ByLaneTool = lanes, NotShown = left == 0 ? null : new Dictionary<string, int> { ["byLaneTool"] = left }, NextStep = left == 0 ? null : nextStep };
    }

    /// <summary>The cursor for the next page of rows, or null at the end.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The page of <paramref name="rows"/> rows from <paramref name="offset"/>, one run through the tables, then repeats, then the never-called lists; every count stays whole.</summary>
    public ActivitySummary Window(int offset, int rows)
    {
        var before = 0;
        var taken = 0;
        var totals = new Dictionary<string, int>();
        List<T> List<T>(string name, IReadOnlyList<T> source)
        {
            var part = ResultPaging.Slice(offset, rows, before, source.Count);
            before += source.Count;
            taken += part.Take;
            totals[name] = source.Count;
            return source.Skip(part.Start).Take(part.Take).ToList();
        }
        Dictionary<string, V> Table<V>(string name, IReadOnlyDictionary<string, V> source) =>
            List(name, source.ToList()).ToDictionary(pair => pair.Key, pair => pair.Value);
        var page = this with
        {
            ByTool = Table(nameof(ByTool), ByTool),
            RefusalsByCode = Table(nameof(RefusalsByCode), RefusalsByCode),
            ByLane = Table(nameof(ByLane), ByLane),
            BySession = Table(nameof(BySession), BySession),
            ByProfile = Table(nameof(ByProfile), ByProfile),
            BySurface = Table(nameof(BySurface), BySurface),
            ByLaneTool = Table(nameof(ByLaneTool), ByLaneTool),
            RepeatsByLaneHour = Table(nameof(RepeatsByLaneHour), RepeatsByLaneHour),
            Repeats = List(nameof(Repeats), Repeats),
            NeverCalledVerbs = List(nameof(NeverCalledVerbs), NeverCalledVerbs),
            NeverCalledDefaultTools = List(nameof(NeverCalledDefaultTools), NeverCalledDefaultTools),
        };
        return page with { RowTotal = before, SectionTotals = totals, NextCursor = ResultPaging.NextCursor(offset, taken, before) };
    }
}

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
        var repeats = all.Where(call => call.ArgHash is not null).GroupBy(call => (call.Lane, call.Tool))
            .Select(group =>
            {
                var distinct = group.Select(call => call.ArgHash).Distinct().Count();
                return new ActivityRepeat(group.Key.Lane, group.Key.Tool, group.Count(), distinct, group.Count() - distinct,
                    group.Count(call => call.Paged));
            })
            .Where(repeat => repeat.Repeated > 0)
            .OrderByDescending(repeat => repeat.Repeated).ThenBy(repeat => repeat.Lane, System.StringComparer.Ordinal)
            .ThenBy(repeat => repeat.Tool, System.StringComparer.Ordinal).ToList();
        var times = all.Where(call => call.At is not null).Select(call => call.At!.Value).ToList();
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
            all.Count(call => call.Lane == "unknown"),
            Count(all.Select(call => call.Surface)),
            new SortedDictionary<string, IReadOnlyDictionary<string, int>>(
                all.GroupBy(call => call.Lane).ToDictionary(group => group.Key, group => (IReadOnlyDictionary<string, int>)Count(group.Select(call => call.Tool))),
                System.StringComparer.Ordinal),
            repeats,
            repeats.Sum(repeat => repeat.Repeated),
            RepeatHours(all),
            times.Count == 0 ? null : times.Min(),
            times.Count == 0 ? null : times.Max(),
            [],
            []);
    }

    // A call repeats when an earlier call by the same lane to the same tool had the same argument hash.
    private static SortedDictionary<string, int> RepeatHours(List<ActivityCall> all)
    {
        var seen = new HashSet<(string, string, string)>();
        var hours = new SortedDictionary<string, int>(System.StringComparer.Ordinal);
        foreach (var call in all.Where(call => call.ArgHash is not null).OrderBy(call => call.At))
        {
            if (seen.Add((call.Lane, call.Tool, call.ArgHash!)) || call.At is not { } at) continue;
            var key = call.Lane + " " + at.UtcDateTime.ToString("yyyy-MM-dd'T'HH", System.Globalization.CultureInfo.InvariantCulture);
            hours[key] = hours.GetValueOrDefault(key) + 1;
        }
        return hours;
    }

    /// <summary>
    /// Adds what the log never mentions: the released catalog verbs, and the given default-profile tools, with no
    /// call under their CLI name or their <c>motif_</c> tool name.
    /// </summary>
    public static ActivitySummary WithNeverCalled(ActivitySummary summary, IEnumerable<string> defaultProfileTools)
    {
        var called = summary.ByTool.Keys.ToHashSet(System.StringComparer.Ordinal);
        return summary with
        {
            NeverCalledVerbs = CommandCatalog.All.Where(command => command.Surface == CommandSurface.Released)
                .Where(command => !called.Contains(command.Name) && !called.Contains(command.AgentToolName))
                .Select(command => command.Name).Order(System.StringComparer.Ordinal).ToList(),
            NeverCalledDefaultTools = defaultProfileTools.Where(tool => !called.Contains(tool)).Order(System.StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>
    /// Reads a call-log day file, or every <c>calls-*.jsonl</c> in a folder; a line that is not a JSON object with a
    /// tool is skipped. The summary also lists the verbs and <paramref name="defaultProfileTools"/> the log never calls.
    /// </summary>
    public static CommandOutcome<ActivitySummary> Read(ActivityRequest request, IEnumerable<string>? defaultProfileTools = null,
        SIL.Motif.Contract.Requests.Actor? actor = null, string? projectPath = null)
    {
        if (actor is not null && ReadFileGuard.CheckDirectory(request.LogPath, projectPath, actor, argument: "log", searchPattern: "calls-*.jsonl") is { } confined)
            return CommandOutcome<ActivitySummary>.Refused(confined);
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
                            Text(entry, "lane"), Text(entry, "session"), Text(entry, "profile"), Text(entry, "surface"),
                            entry["argHash"] is JsonValue { } hash && hash.TryGetValue<string>(out var argHash) ? argHash : null,
                            entry["ts"] is JsonValue { } time && time.TryGetValue<string>(out var stamp)
                                && DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
                                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null,
                            entry["argKeys"] is JsonArray { } keys && keys.Any(key => key?.GetValue<string>() is "cursor" or "page" or "offset")));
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
        return ReadPaging.Fit(request.Limit, request.Cursor, WithNeverCalled(Summarize(calls), defaultProfileTools ?? []).Window,
            page => ReadBudget.CutRow(page, ReadBudget.EnvelopeReserve, cut => page.Cut(cut,
                $"The busiest tools of the lane are kept. Read its tools whole: activity --log {request.LogPath}{(request.Cursor is null ? "" : " --cursor " + request.Cursor)} --limit 1 (an explicit limit is never cut).")));
    }

    private static string Text(JsonObject entry, string name) =>
        entry[name] is JsonValue { } value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : "unknown";

    private static SortedDictionary<string, int> Count(IEnumerable<string> keys) =>
        new(keys.GroupBy(key => key, System.StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count()),
            System.StringComparer.Ordinal);
}
