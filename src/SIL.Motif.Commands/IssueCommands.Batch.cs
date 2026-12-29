using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.LiveHost.Issues;

namespace SIL.Motif.Commands;

public static partial class IssueCommands
{
    private static readonly string[] BatchVerbs = ["add", "edit", "comment", "close", "label-add", "label-remove", "link", "unlink"];

    // The options whose value names an issue, so it may be the @name of one an earlier line added.
    private static readonly string[] IssueValued =
        ["issue", "parent", "blocked-by", "found-during", "follow-up-of", "superseded-by", "merged-into"];

    /// <summary>The lines of a changes file: null for a blank one, and the text itself for one that is not JSON.</summary>
    public static IReadOnlyList<JsonNode?> ReadChanges(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.TrimStart('\uFEFF').Split('\n').Select(line => line.Trim()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines.Select(line =>
        {
            if (line.Length == 0) return null;
            try { return JsonNode.Parse(line); }
            catch (JsonException) { return JsonValue.Create(line); }
        }).ToList();
    }

    /// <summary>
    /// Makes several issue changes with one load and one save, each as its verb makes it. One refused line writes nothing.
    /// </summary>
    public static CommandOutcome<IssueBatchResponse> Batch(BatchIssueRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IssueAuthor.Refuse(actor, request.Person) is { } badPerson) return badPerson.As<IssueBatchResponse>();
        if (request.Changes is not { } changes || changes.All(change => change is null))
            return Invalid<IssueBatchResponse>("Give at least one change.");

        var batch = new IssueBatch(request, actor);
        var outcome = WriteProject(request.FwDataPath, request.ProductVersion, "Change Motif issues", editor =>
        {
            for (var index = 0; index < changes.Count; index++)
                if (changes[index] is { } change) batch.Run(editor, index + 1, change);
            // Thrown inside the unit of work, which rolls every line back.
            if (batch.Refused.Count > 0 || request.DryRun)
            {
                batch.Ended = true;
                throw new MotifIssueWriteException(RefusalCodes.IssueBatchRefused, "Nothing is saved.");
            }
            return new IssueBatchResponse(false, batch.Done);
        }, _ => true);

        if (batch.Refused.Count > 0 && batch.Ended) return batch.Combined().As<IssueBatchResponse>();
        if (request.DryRun && batch.Ended)
            return CommandOutcome<IssueBatchResponse>.Success(new IssueBatchResponse(true, batch.Done));
        return outcome.Succeeded
            ? CommandOutcome<IssueBatchResponse>.Success(outcome.Value! with { Lines = batch.AfterSave() })
            : outcome;
    }

    private sealed class IssueBatch(BatchIssueRequest request, Actor actor)
    {
        private readonly Dictionary<string, (int Line, string? Issue)> _names = new(StringComparer.Ordinal);
        private readonly List<(int Index, IssueResponse Response, Func<IssueResponse, CommandOutcome<IssueResponse>> Run)> _after = [];

        public List<IssueBatchLine> Done { get; } = [];
        public List<(int Line, string Subject, Refusal Refusal)> Refused { get; } = [];
        public bool Ended { get; set; }

        public void Run(MotifIssueEditor editor, int line, JsonNode change)
        {
            var subject = "";
            string? name = null;
            try
            {
                if (change is not JsonObject fields) throw Bad("A change is one JSON object on its own line.");
                var verb = Text(fields, "verb")?.Trim().ToLowerInvariant();
                if (verb is null || !BatchVerbs.Contains(verb))
                    throw Bad("The verb is one of " + string.Join(", ", BatchVerbs) + ".");
                subject = verb + " " + (Plain(fields, "issue") ?? Plain(fields, "title") ?? "");
                name = verb == "add" ? Text(fields, "ref") : null;
                Known(verb, fields);
                if (name is not null && _names.TryGetValue(name, out var taken))
                    throw Bad($"Line {taken.Line} already uses the ref '{name}'.");
                if (name is not null) _names[name] = (line, null);

                var plan = Plan(verb, Resolved(fields));
                if (plan.Refusal is { } refused)
                {
                    Refused.Add((line, subject, refused));
                    return;
                }
                var response = plan.Apply(editor);
                if (name is not null) _names[name] = (line, response.Item.Id);
                if (plan.AfterSave is { } after) _after.Add((Done.Count, response, after));
                Done.Add(new IssueBatchLine(line, verb, response.Item.Id, name, response.Note));
            }
            catch (MotifIssueWriteException refusal)
            {
                Refused.Add((line, subject, RefusalOf(refusal)));
            }
        }

        // What a verb does once the project holds it, such as moving the store's links to a number kept.
        public IReadOnlyList<IssueBatchLine> AfterSave()
        {
            foreach (var (index, response, run) in _after)
                if (run(response) is { Succeeded: true, Value: { } done }) Done[index] = Done[index] with { Note = done.Note };
            return Done;
        }

        public Refusal Combined()
        {
            var message = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
                $"Nothing was written: {Refused.Count} of the {request.Changes.Count(change => change is not null)} changes "))
                .Append(Refused.Count == 1 ? "was refused." : "were refused.");
            foreach (var (line, subject, refusal) in Refused)
                message.Append(CultureInfo.InvariantCulture, $"\nline {line}{(subject.Length == 0 ? "" : ", " + subject.TrimEnd())}: {refusal.Message} [{refusal.Code}]");
            return new Refusal(RefusalCodes.IssueBatchRefused, FailureReason.Refused, message.ToString(),
                new Dictionary<string, string>
                {
                    ["lines"] = string.Join(",", Refused.Select(refused => refused.Line.ToString(CultureInfo.InvariantCulture))),
                });
        }

        private IssuePlan Plan(string verb, JsonObject fields)
        {
            var (path, version) = (request.FwDataPath, request.ProductVersion);
            var item = Text(fields, "issue")?.Trim() ?? "";
            if (verb != "add" && item.Length == 0) throw Bad("Name the issue, as \"issue\": \"BI-n\".");
            var person = Text(fields, "person") ?? request.Person;
            string? Interpretation() => Text(fields, "interpretation") ?? request.Interpretation;
            return verb switch
            {
                "add" => PlanAdd(new AddIssueRequest(path, version, Text(fields, "title")!, Text(fields, "intent"),
                    Text(fields, "parent"), Whole(fields, "at"), Text(fields, "scope"), Text(fields, "word-set"),
                    List(fields, "words"), Text(fields, "effect"), Whole(fields, "rung"), Text(fields, "guide"),
                    List(fields, "label"), List(fields, "blocked-by"), List(fields, "cite"), Switch(fields, "question"),
                    Rungs(fields), Interpretation(), person, Whole(fields, "number")), actor),
                "edit" => PlanEdit(new EditIssueRequest(path, version, item, Text(fields, "title"), Text(fields, "intent"),
                    Text(fields, "scope"), Text(fields, "parent"), Switch(fields, "no-parent"), Whole(fields, "at"),
                    Whole(fields, "rung"), Text(fields, "guide"), Rungs(fields), Switch(fields, "clear-filed-by"),
                    Interpretation(), person), actor),
                "close" => PlanClose(new CloseIssueRequest(path, version, item, Switch(fields, "done"), Text(fields, "answer"),
                    Text(fields, "guide"), Text(fields, "drop"), Text(fields, "superseded-by"), Text(fields, "merged-into"),
                    Switch(fields, "cascade"), Interpretation(), person), actor),
                "comment" => PlanComment(new CommentIssueRequest(path, version, item, Text(fields, "text")!, person), actor),
                "label-add" => PlanAddLabels(new AddIssueLabelRequest(path, version, item, List(fields, "label") ?? [],
                    Interpretation(), person), actor),
                "label-remove" => PlanRemoveLabels(new RemoveIssueLabelRequest(path, version, item, List(fields, "label") ?? [],
                    Interpretation(), person), actor),
                "link" => PlanLink(new LinkIssueRequest(path, version, item, Text(fields, "blocked-by"),
                    Text(fields, "found-during"), Text(fields, "follow-up-of"), Text(fields, "resolved-by"), Text(fields, "guide"),
                    Text(fields, "needs-decision"), Text(fields, "ask"), Interpretation(), person), actor),
                _ => PlanUnlink(new UnlinkIssueRequest(path, version, item, Text(fields, "blocked-by"),
                    Text(fields, "found-during"), Text(fields, "follow-up-of"), Text(fields, "resolved-by"), Text(fields, "guide"),
                    Text(fields, "needs-decision"), Text(fields, "answer"), Interpretation(), person), actor),
            };
        }

        // The verb's own options under their own names, so a misspelt one is refused and not dropped.
        private static void Known(string verb, JsonObject fields)
        {
            var command = "issue " + verb.Replace('-', ' ');
            var names = CommandCatalog.Find(command)!.Cli!.Syntax!.Options.Select(option => option.Name)
                .Where(name => name != "project").Append("verb").Append("issue").ToHashSet(StringComparer.Ordinal);
            if (verb == "add")
            {
                names.Remove("issue");
                names.Add("ref");
            }
            if (verb.StartsWith("label-", StringComparison.Ordinal)) names.Add("label");
            if (fields.Select(pair => pair.Key).FirstOrDefault(key => !names.Contains(key)) is { } unknown)
                throw Bad($"'{unknown}' is not an option of {command}. It takes {string.Join(", ", names.Order(StringComparer.Ordinal))}.");
        }

        private JsonObject Resolved(JsonObject fields)
        {
            var copy = fields.DeepClone().AsObject();
            foreach (var key in IssueValued)
            {
                if (copy[key] is JsonArray array)
                    copy[key] = new JsonArray(array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text)
                        ? JsonValue.Create(Named(text)) : item?.DeepClone()).ToArray());
                else if (copy[key] is JsonValue value && value.TryGetValue<string>(out var text))
                    copy[key] = string.Join(",", text.Split(',').Select(part => Named(part.Trim())));
            }
            return copy;
        }

        private string Named(string reference)
        {
            if (!reference.StartsWith('@')) return reference;
            if (!_names.TryGetValue(reference[1..], out var named)) throw Bad($"No earlier add line gives the ref '{reference[1..]}'.");
            return named.Issue ?? throw Bad($"It uses {reference}, which line {named.Line} did not add.");
        }

        private static MotifIssueWriteException Bad(string message) => new(RefusalCodes.IssueInvalid, message);

        private static string? Plain(JsonObject fields, string key) =>
            fields[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static string? Text(JsonObject fields, string key)
        {
            if (fields[key] is not { } node) return null;
            if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
            // --needs-decision takes no value on the command line, which reads as true.
            if (key == "needs-decision" && node is JsonValue flag && flag.TryGetValue<bool>(out var on) && on) return "true";
            throw Bad($"\"{key}\" takes text.");
        }

        private static int? Whole(JsonObject fields, string key) =>
            fields[key] is { } node ? Whole(node, key) : null;

        private static int Whole(JsonNode node, string key) =>
            node is JsonValue value && (value.TryGetValue<int>(out var number) ||
                value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number))
                ? number
                : throw Bad($"\"{key}\" takes a whole number from 1.");

        private static bool Switch(JsonObject fields, string key)
        {
            if (fields[key] is not { } node) return false;
            return node is JsonValue value && value.TryGetValue<bool>(out var on) ? on : throw Bad($"\"{key}\" takes true or false.");
        }

        private static string[]? List(JsonObject fields, string key)
        {
            if (fields[key] is not { } node) return null;
            if (node is JsonArray array)
                return array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text)
                    ? text : throw Bad($"\"{key}\" takes text or a list of texts.")).ToArray();
            return Text(fields, key)!.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static int[]? Rungs(JsonObject fields)
        {
            if (fields["rung-tried"] is not { } node) return null;
            var items = node is JsonArray array ? array.Select(item => item!)
                : node is JsonValue value && value.TryGetValue<string>(out var text)
                    ? text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part => (JsonNode)JsonValue.Create(part))
                    : [node];
            return items.Select(item => Whole(item, "rung-tried")).ToArray();
        }
    }
}
