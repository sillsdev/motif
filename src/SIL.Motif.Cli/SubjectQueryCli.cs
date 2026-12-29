using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host.Output;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli;

/// <summary>The CLI side of <c>motif query &lt;subject&gt;</c>: reads the flags, runs the shared read and renders it.</summary>
internal static class SubjectQueryCli
{
    private static readonly IReadOnlyList<string> Names =
        CliFlagCheck.DeclaredFlags("query subject") ?? [];

    /// <summary>Whether <paramref name="positionals"/> name a subject this reader serves.</summary>
    internal static bool Handles(IReadOnlyList<string> positionals) =>
        positionals.Count > 0 && ReadSubjects.Find(positionals[0]) is not null;

    /// <summary>The result of the invocation, or null when its words and flags are not a well-formed subject read.</summary>
    internal static CommandResult? Run(IReadOnlyList<string> positionals, IReadOnlyDictionary<string, string> flags, bool asJson, Actor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (positionals.Count != 1 || flags.Keys.Any(name => !Names.Contains(name)) ||
            flags.Any(pair => pair.Value == "true" && pair.Key is not ("force" or "fold-case" or "no-wait" or "split-hyphens" or "affected" or "json" or "schema"))) return null;
        var subject = positionals[0];
        if (flags.ContainsKey("schema"))
            return flags.Keys.All(name => name is "schema" or "json") ? new CommandResult(0, SubjectSchema.Describe(ReadSubjects.Find(subject)!).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n") : null;
        var at = flags.GetValueOrDefault("at");
        var project = flags.GetValueOrDefault("project");
        if (project is null && subject != ReadSubjects.Words.Name && !(at?.StartsWith("file:", StringComparison.Ordinal) ?? false)) return null;
        if (flags.TryGetValue("batch", out var batch))
            return flags.Keys.All(name => name is "project" or "batch" or "at" or "in" or "json") ? RunBatch(project, subject, batch, at, flags.GetValueOrDefault("in"), asJson, actor) : null;
        var (window, refusal) = PagingFlags.Read(flags, SIL.Motif.Contract.Responses.ResultPaging.MaxLimit);
        if (refusal is not null) return CommandTextRenderer.Render(CommandOutcome<JsonObject>.Refused(refusal), asJson);
        if (!int.TryParse(flags.GetValueOrDefault("examples", "0"), NumberStyles.None, CultureInfo.InvariantCulture, out var examples)) return null;
        if (!int.TryParse(flags.GetValueOrDefault("max-x", "0"), NumberStyles.None, CultureInfo.InvariantCulture, out var maxX)) return null;
        long? budgetMs = null;
        if (flags.TryGetValue("budget-ms", out var budgetText))
        {
            if (!long.TryParse(budgetText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedBudget)) return null;
            budgetMs = parsedBudget;
        }
        var request = new SubjectQueryRequest(project, subject, at, flags.GetValueOrDefault("where"), flags.GetValueOrDefault("select"),
            flags.GetValueOrDefault("group"), flags.GetValueOrDefault("having"), examples, flags.GetValueOrDefault("sort"), flags.ContainsKey("limit") ? window.Limit : null,
            flags.GetValueOrDefault("cursor"), flags.GetValueOrDefault("out"), flags.GetValueOrDefault("format"),
            flags.TryGetValue("force", out var forceValue) && !string.Equals(forceValue, "false", StringComparison.OrdinalIgnoreCase),
            flags.ContainsKey("fold-case"),
            flags.GetValueOrDefault("in"), flags.GetValueOrDefault("vs"),
            flags.TryGetValue("twin", out var twin) ? twin.Split('\n', StringSplitOptions.RemoveEmptyEntries) : null, flags.ContainsKey("no-wait"), flags.GetValueOrDefault("sample"), flags.GetValueOrDefault("signature"),
            flags.GetValueOrDefault("pair"), flags.GetValueOrDefault("x"), flags.GetValueOrDefault("with"), flags.ContainsKey("max-x") ? maxX : null,
            flags.GetValueOrDefault("segments"), flags.ContainsKey("split-hyphens"), flags.ContainsKey("affected"), budgetMs,
            flags.GetValueOrDefault("expect-loss"), flags.GetValueOrDefault("expect-changed"), flags.GetValueOrDefault("expect-gold-doubled"),
            flags.GetValueOrDefault("scope"), flags.GetValueOrDefault("max-words"));
        var outcome = SubjectQueryCommand.Run(request, actor, cancellationToken,
            line => InvocationOutput.Notice(NoticeKinds.Progress, line));
        return Finish(outcome, asJson, flags, positionals);
    }

    /// <summary>The answer rendered whole; the exit code is 6, the Trial's loss code, when the answer holds an <c>expectations</c> block that is not met.</summary>
    internal static CommandResult Finish(CommandOutcome<JsonObject> outcome, bool asJson, IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals)
    {
        var exit = outcome.Succeeded && outcome.Value!["expectations"]?["met"]?.GetValue<bool>() == false ? FailureEnvelope.TrialLossExitCode : 0;
        if (asJson || !outcome.Succeeded)
        {
            var rendered = CommandTextRenderer.Render(outcome, asJson);
            return exit != 0 && rendered.ExitCode == 0 ? rendered with { ExitCode = exit } : rendered;
        }
        if (outcome.Value!["manifests"] is not null)
            return new CommandResult(exit, RenderManifestsText(outcome.Value!));
        return new CommandResult(exit, RenderText(outcome.Value!, flags, positionals));
    }

    // One JSON object per input line, one JSON line out, all answered from a single open of the state.
    private static CommandResult RunBatch(string? project, string subject, string source, string? at, string? words, bool asJson, Actor actor)
    {
        string text;
        try { text = source == "-" ? InvocationInput.ReadAllStdin() : File.ReadAllText(source); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CommandTextRenderer.Render(SubjectEngine.Refuse<JsonObject>(ReadSubjects.Find(subject)!, $"--batch could not read '{source}': {exception.Message}", "batch", [], "motif query entries --batch queries.jsonl"), asJson);
        }
        var slots = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)
            .Select((line, index) => SubjectQueryCommand.ParseBatchLine(index + 1, line, subject)).ToList();
        var outcome = SubjectQueryCommand.RunBatch(project, at, slots, actor, source: words);
        if (!outcome.Succeeded) return CommandTextRenderer.Render(outcome, asJson);
        return new CommandResult(0, string.Concat(outcome.Value!.Select(line => line.ToJsonString() + "\n")));
    }

    internal static string RenderManifestsText(JsonObject receipt)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# manifests for trial {Cell(receipt["jobId"])} in {Cell(receipt["dir"])}\n");
        if (receipt["manifests"] is JsonArray manifests)
            foreach (var item in manifests.OfType<JsonObject>())
                text.Append(CultureInfo.InvariantCulture,
                    $"# manifest {Cell(item["kind"])}: {Cell(item["rows"])} rows ({Cell(item["readings"])} readings) -> {Cell(item["path"])} ({Cell(item["sha256"])})\n");
        if (receipt["remapped"] is JsonObject remapped)
        {
            var target = Cell(remapped["path"]);
            text.Append(CultureInfo.InvariantCulture,
                $"# remapped: {Cell(remapped["rows"])} rows ({Cell(remapped["readings"])} readings){(target.Length > 0 ? $" -> {target}" : "")}\n");
        }
        if (receipt["senseChanges"] is JsonObject senseChanges)
        {
            var target = Cell(senseChanges["path"]);
            text.Append(CultureInfo.InvariantCulture,
                $"# senseChanges: {Cell(senseChanges["rows"])} rows ({Cell(senseChanges["pairs"])} pairs){(target.Length > 0 ? $" -> {target}" : "")}\n");
        }
        return text.ToString();
    }

    // A header comment, then one tab-separated line per row or group; an out receipt replaces the rows.
    internal static string RenderText(JsonObject answer, IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals)
    {
        var text = new StringBuilder();
        if (answer["partial"] is { } partial) text.Append("# ").Append(partial.GetValue<string>()).Append('\n');
        var total = answer["total"];
        text.Append(CultureInfo.InvariantCulture, $"# {answer["subject"]} at {answer["at"]}");
        if (total is not null) text.Append(CultureInfo.InvariantCulture, $": {total} matched");
        text.Append('\n');
        if (answer["warnings"] is JsonArray warnings)
            foreach (var warning in warnings) text.Append("# warning: ").Append(warning!.GetValue<string>()).Append('\n');
        if (answer["maxWords"] is JsonObject maxWords && maxWords["limited"]?.GetValue<bool>() == true)
            text.Append(CultureInfo.InvariantCulture,
                $"# max-words: {Cell(maxWords["limit"])} (seed {Cell(maxWords["seed"])}); {Cell(maxWords["parsed"])} parsed, {Cell(maxWords["notParsed"])} not parsed of {Cell(maxWords["total"])}\n");
        if ((answer["maxWords"] as JsonObject)?["reused"] is { } reused && reused.GetValue<int>() > 0)
            text.Append(CultureInfo.InvariantCulture, $"# {reused} words from earlier queries\n");
        // What an incomplete or partly read parse must be read with.
        foreach (var block in new[] { answer["readingsInfo"], answer["vsInfo"] }.OfType<JsonObject>())
            if (block["complete"]?.GetValue<bool>() == false && block["note"] is { } note)
                text.Append("# warning: ").Append(Clean(note.GetValue<string>())).Append('\n');
        foreach (var realized in (answer["realizes"] as JsonArray ?? []).OfType<JsonObject>())
            if ((realized["parse"] as JsonObject)?["note"] is { } note)
                text.Append("# warning: ").Append(Clean(note.GetValue<string>())).Append('\n');
        if ((answer["affected"] as JsonObject)?["noBaselineRow"] is { } noRow)
            text.Append(CultureInfo.InvariantCulture, $"# noBaselineRow: {noRow}\n");
        if ((answer["screenCost"] as JsonObject)?["line"] is { } screenLine)
            text.Append("# ").Append(screenLine.GetValue<string>()).Append('\n');
        if (answer["out"] is JsonObject receipt)
            text.Append(CultureInfo.InvariantCulture, $"# wrote {receipt["rows"]}{(total is null ? "" : " of " + total.ToJsonString())} rows to {receipt["path"]} ({receipt["format"]}) {receipt["sha256"]}\n");
        if (answer["expectations"] is JsonObject expectations)
        {
            text.Append(CultureInfo.InvariantCulture, $"# expectations: {(expectations["met"]!.GetValue<bool>() ? "met" : "not met")}, {expectations["undeclared"]} undeclared of lost {expectations["lost"]!["words"]}, changed {expectations["changed"]!["words"]}, doubled {expectations["doubled"]!["words"]}{(expectations["partial"] is { } only ? "; " + only.GetValue<string>() : "")}\n");
            foreach (var word in expectations["undeclaredWords"] as JsonArray ?? [])
                text.Append(CultureInfo.InvariantCulture, $"# undeclared {word!["changeKind"]}: {word["form"]} ({word["tokens"]} tokens)\n");
        }
        var items = (answer["rows"] ?? answer["groups"]) as JsonArray;
        if (items is { Count: > 0 })
        {
            text.Append("# ").Append(string.Join('\t', items[0]!.AsObject().Select(pair => pair.Key))).Append('\n');
            foreach (var item in items) foreach (var line in RowLines(item!.AsObject())) text.Append(line).Append('\n');
        }
        if (answer["nextCursor"] is { } cursor)
            text.Append("# Next: ").Append(PagingFlags.NextCommand("query", positionals, flags, cursor.GetValue<string>(),
                int.TryParse(flags.GetValueOrDefault("limit"), out var limit) ? limit : null)).Append('\n');
        return text.ToString();
    }

    private static string Cell(JsonNode? node) => Clean(node switch
    {
        null => "",
        JsonArray array => string.Join('|', array.Select(Cell)),
        JsonObject obj => string.Join(';', obj.Select(pair => pair.Key + "=" + Cell(pair.Value))),
        JsonValue value => value.TryGetValue<string>(out var s) ? s : value.ToJsonString(),
        _ => node.ToJsonString(),
    });

    private static string Clean(string text) => text.Replace('\t', ' ').Replace('\n', ' ');

    // A nested item or list of items prints its count in the row and one indented line per item with every column.
    private static IEnumerable<string> RowLines(JsonObject item)
    {
        static IEnumerable<JsonObject> Items(JsonNode? node) => node switch
        {
            JsonObject obj => [obj],
            JsonArray { Count: > 0 } list when list[0] is JsonObject => list.Select(child => child!.AsObject()),
            _ => [],
        };
        var nested = item.Where(pair => Items(pair.Value).Any()).ToArray();
        yield return string.Join('\t', item.Select(pair => nested.Contains(pair) ? Items(pair.Value).Count().ToString(CultureInfo.InvariantCulture) : Cell(pair.Value)));
        foreach (var pair in nested)
            foreach (var child in Items(pair.Value))
                yield return "  " + pair.Key + "\t" + string.Join('\t', child.Select(c => c.Key + "=" + Cell(c.Value)));
    }
}
