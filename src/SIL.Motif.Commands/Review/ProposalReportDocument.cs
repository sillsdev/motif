using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SIL.Motif.Commands.Review;

/// <summary>One word of a Trial's change, with how often the Baseline holds it.</summary>
internal sealed record ReportWord(string Form, long Tokens, string Kind, long Before, long After);

/// <summary>One word and the parser work it took.</summary>
internal sealed record ReportWork(string Form, long Work);

/// <summary>The words a Trial gained, lost and changed, each list in the order the report shows it.</summary>
internal sealed record ReportWords(IReadOnlyList<ReportWord> Gained, IReadOnlyList<ReportWord> Lost,
    IReadOnlyList<ReportWord> Changed, IReadOnlyDictionary<string, int> ChangedByKind, int Same, int Unjudged);

/// <summary>Parser work before and after, every word's number kept so the report can cut the lists to size.</summary>
internal sealed record ReportParserWork(long BeforeTotal, long AfterTotal, IReadOnlyList<ReportWork> Before, IReadOnlyList<ReportWork> After);

/// <summary>The grammar warnings the Trial added and removed, and how many stay open.</summary>
internal sealed record ReportWarnings(long Open, IReadOnlyList<string> Added, IReadOnlyList<string> Removed);

/// <summary>The gate as the report states it.</summary>
internal sealed record ReportGate(string State, string? WasState, string? Reason, long LostWords, long StoppedWords);

/// <summary>The latest Trial, with a null part and its reason where the stored evidence cannot supply it.</summary>
internal sealed record ReportTrial(string JobId, string Scope, string? FinishedUtc, bool Current, ReportGate Gate,
    ReportWords? Words, ReportParserWork? ParserWork, ReportWarnings? Warnings, IReadOnlyDictionary<string, string> Unavailable);

/// <summary>Everything the report says, before it is cut to size and written.</summary>
internal sealed record ReportData(string ProposalId, string? Label, string Status,
    IReadOnlyList<(string Kind, string? Target, string Summary)> Operations, IReadOnlyList<string> Prerequisites,
    ReportTrial? Trial, string? Notice, JsonObject? Parsimony, string Next);

/// <summary>Cuts the report to its byte budget and writes it as a JSON document or as markdown.</summary>
internal static class ProposalReportDocument
{
    /// <summary>The most bytes a report writes; the margin under 8 KB keeps the MCP envelope inside the read budget.</summary>
    internal const int MaxBytes = 7936;

    private const int FormLength = 40;
    private const int TargetLength = 48;
    private const int SummaryLength = 80;
    private const int WarningLength = 100;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The document as it is written: compact, with letters left as letters.</summary>
    internal static string ToJson(JsonObject report) => report.ToJsonString(Compact);

    /// <summary>Renders the report in <paramref name="format"/>, shortening lists (words, then warnings, then operations) until it fits.</summary>
    internal static (JsonObject Report, string Text) Render(ReportData data, string format, int cap)
    {
        foreach (var (words, warnings, operations) in Steps(cap))
        {
            var cuts = new List<JsonNode>();
            var report = Document(data, words, warnings, operations, cap, cuts);
            var text = format == "json" ? ToJson(report) : Markdown(report);
            if (Encoding.UTF8.GetByteCount(text) <= MaxBytes || (words, warnings, operations) == (0, 0, 0)) return (report, text);
        }
        throw new InvalidOperationException("unreachable: the last step shows no list items");
    }

    private static IEnumerable<(int Words, int Warnings, int Operations)> Steps(int cap)
    {
        foreach (var words in Halving(cap)) yield return (words, cap, cap);
        foreach (var warnings in Halving(cap).Skip(1)) yield return (0, warnings, cap);
        foreach (var operations in Halving(cap).Skip(1)) yield return (0, 0, operations);
    }

    private static IEnumerable<int> Halving(int cap)
    {
        for (var n = cap; n > 0; n /= 2) yield return n;
        yield return 0;
    }

    internal static string Clip(string? text, int length)
    {
        if (text is null || text.Length <= length) return text ?? "";
        var end = length - 1;
        if (char.IsLowSurrogate(text[end])) end--;
        return text[..end] + "…";
    }

    private static JsonArray Top<T>(string list, IReadOnlyList<T> all, int shown, int requested, List<JsonNode> cuts,
        Func<T, JsonNode> row)
    {
        var array = new JsonArray();
        foreach (var item in all.Take(shown)) array.Add(row(item));
        var wanted = Math.Min(all.Count, requested);
        if (array.Count < wanted)
            cuts.Add(new JsonObject { ["list"] = list, ["shown"] = array.Count, ["of"] = all.Count });
        return array;
    }

    private static JsonObject Document(ReportData data, int words, int warnings, int operations, int requested, List<JsonNode> cuts)
    {
        var report = new JsonObject { ["schema"] = ProposalReport.Schema };
        if (data.Notice is not null) report["notice"] = data.Notice;
        report["proposalId"] = data.ProposalId;
        report["label"] = data.Label is null ? null : Clip(data.Label, SummaryLength);
        report["status"] = data.Status;
        var ops = Top("grammarChange.operations", data.Operations, operations, requested, cuts, operation => new JsonObject
        {
            ["kind"] = operation.Kind,
            ["target"] = operation.Target is null ? null : Clip(operation.Target, TargetLength),
            ["summary"] = Clip(operation.Summary, SummaryLength),
        });
        report["grammarChange"] = new JsonObject
        {
            ["operations"] = ops,
            ["operationCount"] = data.Operations.Count,
            ["omitted"] = data.Operations.Count - ops.Count,
            ["prerequisites"] = new JsonArray(data.Prerequisites.Select(id => (JsonNode?)id).ToArray()),
        };

        var trial = data.Trial;
        if (trial is null)
        {
            report["trial"] = null;
            report["words"] = null;
            report["parserWork"] = null;
            report["warnings"] = null;
        }
        else
        {
            report["trial"] = new JsonObject
            {
                ["jobId"] = trial.JobId,
                ["scope"] = trial.Scope,
                ["finishedUtc"] = trial.FinishedUtc,
                ["current"] = trial.Current,
                ["gate"] = new JsonObject
                {
                    ["state"] = trial.Gate.State,
                    ["wasState"] = trial.Gate.WasState,
                    ["reason"] = trial.Gate.Reason is null ? null : Clip(trial.Gate.Reason, SummaryLength * 2),
                    ["lostWords"] = trial.Gate.LostWords,
                    ["stoppedWords"] = trial.Gate.StoppedWords,
                },
            };
            if (trial.Gate.WasState is null) ((JsonObject)((JsonObject)report["trial"]!)["gate"]!).Remove("wasState");
            if (trial.Gate.Reason is null) ((JsonObject)((JsonObject)report["trial"]!)["gate"]!).Remove("reason");
            report["words"] = trial.Words is null ? null : Words(trial.Words, words, requested, cuts);
            report["parserWork"] = trial.ParserWork is null ? null : new JsonObject
            {
                ["before"] = Work("parserWork.before", trial.ParserWork.BeforeTotal, trial.ParserWork.Before, words, requested, cuts),
                ["after"] = Work("parserWork.after", trial.ParserWork.AfterTotal, trial.ParserWork.After, words, requested, cuts),
            };
            report["warnings"] = trial.Warnings is null ? null : Warnings(trial.Warnings, warnings, requested, cuts);
            if (trial.Unavailable.Count > 0)
            {
                var unavailable = new JsonObject();
                foreach (var (name, reason) in trial.Unavailable) unavailable[name] = reason;
                report["unavailable"] = unavailable;
            }
        }

        if (data.Parsimony is not null) report["parsimony"] = data.Parsimony.DeepClone();
        report["noTrialYet"] = trial is null;
        if (cuts.Count > 0)
        {
            report["truncated"] = new JsonObject
            {
                ["lists"] = new JsonArray(cuts.ToArray()),
                ["see"] = $"motif proposal trial {data.ProposalId} --out <file.jsonl> writes every word; lower --words to fit more lists.",
            };
        }
        report["next"] = data.Next;
        return report;
    }

    private static JsonObject Words(ReportWords words, int shown, int requested, List<JsonNode> cuts)
    {
        JsonObject Section(string name, IReadOnlyList<ReportWord> list)
        {
            var top = Top("words." + name, list, shown, requested, cuts, word => new JsonObject
            {
                ["form"] = Clip(word.Form, FormLength),
                ["tokens"] = word.Tokens,
                ["kind"] = word.Kind,
                ["before"] = word.Before,
                ["after"] = word.After,
            });
            return new JsonObject
            {
                ["count"] = list.Count,
                ["tokens"] = list.Sum(word => word.Tokens),
                ["top"] = top,
                ["omitted"] = list.Count - top.Count,
            };
        }

        var changed = Section("changed", words.Changed);
        var byKind = new JsonObject();
        foreach (var (kind, count) in words.ChangedByKind) byKind[kind] = count;
        changed["byKind"] = byKind;
        return new JsonObject
        {
            ["gained"] = Section("gained", words.Gained),
            ["lost"] = Section("lost", words.Lost),
            ["changed"] = changed,
            ["same"] = words.Same,
            ["unjudged"] = words.Unjudged,
        };
    }

    private static JsonObject Work(string name, long total, IReadOnlyList<ReportWork> list, int shown, int requested, List<JsonNode> cuts)
    {
        var top = Top(name, list, shown, requested, cuts, word => new JsonObject { ["form"] = Clip(word.Form, FormLength), ["work"] = word.Work });
        return new JsonObject { ["total"] = total, ["top"] = top, ["omitted"] = list.Count - top.Count };
    }

    private static JsonObject Warnings(ReportWarnings warnings, int shown, int requested, List<JsonNode> cuts)
    {
        var added = Top("warnings.added", warnings.Added, shown, requested, cuts, text => Clip(text, WarningLength));
        var removed = Top("warnings.removed", warnings.Removed, shown, requested, cuts, text => Clip(text, WarningLength));
        return new JsonObject
        {
            ["open"] = warnings.Open,
            ["addedCount"] = warnings.Added.Count,
            ["removedCount"] = warnings.Removed.Count,
            ["added"] = added,
            ["removed"] = removed,
            ["omitted"] = warnings.Added.Count - added.Count + warnings.Removed.Count - removed.Count,
        };
    }

    private static string Markdown(JsonObject report)
    {
        var text = new StringBuilder();
        text.Append("# Proposal ").Append(report["proposalId"]).Append(report["label"] is { } label ? " \"" + label + "\"" : "")
            .Append("   status: ").AppendLine(report["status"]!.ToString()).AppendLine();
        if (report["notice"] is { } notice) text.Append("**").Append(notice).AppendLine("**").AppendLine();
        var change = report["grammarChange"]!;
        text.AppendLine("## Grammar change").AppendLine();
        text.Append(change["operationCount"]).Append(" operation(s)");
        var prerequisites = change["prerequisites"]!.AsArray();
        if (prerequisites.Count > 0) text.Append(" (prerequisites: ").Append(string.Join(", ", prerequisites.Select(id => id!.ToString()))).Append(')');
        text.AppendLine();
        foreach (var operation in change["operations"]!.AsArray())
            text.Append("- ").Append(operation!["summary"]).Append(operation["target"] is { } target ? " (" + target + ")" : "").AppendLine();
        if ((int)change["omitted"]! > 0) text.Append("- and ").Append(change["omitted"]).AppendLine(" more");
        text.AppendLine();
        if (report["trial"] is not JsonObject trial)
        {
            text.AppendLine("no Trial yet. Run `motif proposal trial <id>`.").AppendLine();
        }
        else
        {
            var gate = trial["gate"]!;
            text.Append("## Latest Trial ").Append(trial["jobId"]).Append(" (").Append(trial["scope"]).Append(")")
                .Append(", gate: ").Append(gate["state"]).Append(gate["wasState"] is { } was ? " (was " + was + ")" : "")
                .Append(gate["reason"] is { } reason ? " - " + reason : "").AppendLine().AppendLine();
            text.Append("Lost words ").Append(gate["lostWords"]).Append(", stopped words ").Append(gate["stoppedWords"]).AppendLine().AppendLine();
            if (report["words"] is JsonObject words)
            {
                foreach (var name in new[] { "gained", "lost", "changed" })
                {
                    var section = words[name]!;
                    text.Append("- ").Append(name).Append(' ').Append(section["count"]).Append(" words (").Append(section["tokens"]).AppendLine(" tokens)");
                    foreach (var word in section["top"]!.AsArray())
                        text.Append("  - ").Append(word!["form"]).Append(" x").Append(word["tokens"]).Append(' ').Append(word["kind"])
                            .Append(' ').Append(word["before"]).Append(" -> ").AppendLine(word["after"]!.ToString());
                    if ((int)section["omitted"]! > 0) text.Append("  - and ").Append(section["omitted"]).AppendLine(" more");
                }
                text.Append("- same ").Append(words["same"]).Append(", unjudged ").AppendLine(words["unjudged"]!.ToString()).AppendLine();
            }
            if (report["parserWork"] is JsonObject work)
            {
                text.AppendLine("## Parser work").AppendLine();
                foreach (var side in new[] { "before", "after" })
                {
                    var part = work[side]!;
                    text.Append("- ").Append(side).Append(' ').Append(part["total"]);
                    var top = part["top"]!.AsArray();
                    if (top.Count > 0) text.Append(": ").Append(string.Join(", ", top.Select(word => word!["form"] + " " + word["work"])));
                    if ((int)part["omitted"]! > 0) text.Append(", and ").Append(part["omitted"]).Append(" more");
                    text.AppendLine();
                }
                text.AppendLine();
            }
            if (report["warnings"] is JsonObject warnings)
            {
                text.AppendLine("## Open warnings").AppendLine().Append(warnings["open"]).Append(" open, ").Append(warnings["addedCount"])
                    .Append(" added, ").Append(warnings["removedCount"]).AppendLine(" removed");
                foreach (var side in new[] { "added", "removed" })
                    foreach (var warning in warnings[side]!.AsArray()) text.Append("- ").Append(side).Append(": ").AppendLine(warning!.ToString());
                if ((int)warnings["omitted"]! > 0) text.Append("- and ").Append(warnings["omitted"]).AppendLine(" more");
                text.AppendLine();
            }
            if (report["unavailable"] is JsonObject unavailable)
                foreach (var (name, because) in unavailable) text.Append("- ").Append(name).Append(" unavailable: ").AppendLine(because!.ToString());
        }
        if (report["parsimony"] is JsonObject parsimony)
            text.AppendLine("## Parsimony").AppendLine().AppendLine(parsimony["state"]!.ToString() == "measured"
                ? $"Report {parsimony["reportId"]}: {parsimony["findings"]} finding(s)" : "not measured");
        if (report["truncated"] is JsonObject truncated)
        {
            text.Append("Cut for size: ").AppendLine(string.Join(", ", truncated["lists"]!.AsArray()
                .Select(cut => $"{cut!["list"]} {cut["shown"]} of {cut["of"]}")));
            text.AppendLine(truncated["see"]!.ToString());
        }
        text.Append("Next: ").AppendLine(report["next"]?.ToString() ?? "");
        return text.ToString();
    }
}
