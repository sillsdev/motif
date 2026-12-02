using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli;

/// <summary>The CLI side of <c>motif lexicon find</c>: reads the flags, runs the shared query and renders it.</summary>
internal static class LexiconFindCli
{
    private static readonly string[] Names =
    [
        "project", "query", "exact", "morph-type", "affix", "category", "headword", "headword-contains", "has-gloss",
        "form-regex", "suffix", "class", "environment", "stem-name", "used-by", "class-restricted", "detail", "cursor", "limit", "id-format", "at", "json",
    ];

    /// <summary>The result of the invocation, or null when its words and flags are not a well-formed <c>lexicon find</c>.</summary>
    internal static CommandResult? Run(IReadOnlyList<string> positionals, IReadOnlyDictionary<string, string> flags, bool asJson)
    {
        if (positionals is not ["find"] || !flags.TryGetValue("project", out var project) ||
            flags.Keys.Any(name => !Names.Contains(name) && name != "batch")) return null;
        if (flags.TryGetValue("batch", out var batch))
            return flags.Keys.All(name => name is "project" or "batch" or "at" or "json") && batch != "true"
                ? RunBatch(project, batch, flags.GetValueOrDefault("at"), asJson) : null;
        var (request, refusal) = Build(project, flags);
        if (request is null && refusal is null) return null;
        if (refusal is not null) return CommandTextRenderer.Render(CommandOutcome<JsonObject>.Refused(refusal), asJson);
        var outcome = LexiconFindCommand.Find(request!);
        if (asJson || !outcome.Succeeded) return CommandTextRenderer.Render(outcome, asJson);
        var next = outcome.Value!["nextCursor"] is { } cursor
            ? "# Next: " + PagingFlags.NextCommand("lexicon", positionals, flags, cursor.GetValue<string>(), request!.Limit) + "\n" : "";
        return new CommandResult(0, RenderPage(outcome.Value!) + next);
    }

    // One JSON object per input line, one JSON line out, all answered from a single open of the Baseline.
    private static CommandResult RunBatch(string project, string source, string? at, bool asJson)
    {
        string[] lines;
        try { lines = ReadSource(source).Split('\n'); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Refuse($"--batch could not read '{source}': {exception.Message}", asJson);
        }
        var slots = new List<(JsonNode Query, Refusal? Bad)>();
        var requests = new List<LexiconFindRequest>();
        foreach (var raw in lines.Select(line => line.Trim()).Where(line => line.Length > 0))
        {
            JsonObject? input;
            try { input = JsonNode.Parse(raw) as JsonObject; }
            catch (System.Text.Json.JsonException) { input = null; }
            if (input is null)
            {
                slots.Add((JsonValue.Create(raw)!, BadLine(slots.Count + 1, "is not a JSON object")));
                continue;
            }
            var pairs = input.ToDictionary(pair => pair.Key, pair => pair.Value switch
            {
                JsonValue value when value.TryGetValue<string>(out var text) => text,
                JsonValue value => value.ToJsonString(),
                _ => "",
            }, StringComparer.Ordinal);
            var unknown = pairs.Keys.Where(name => name is not "project" and not "json" && !Names.Contains(name)).ToArray();
            var (request, refusal) = unknown.Length > 0
                ? (null, BadLine(slots.Count + 1, "names unknown filter(s) " + string.Join(", ", unknown)))
                : Build(project, pairs);
            if (request is null)
            {
                slots.Add((input, refusal ?? BadLine(slots.Count + 1, "has a malformed filter value")));
                continue;
            }
            slots.Add((input, null));
            requests.Add(request with { At = at });
        }
        var outcome = LexiconFindCommand.FindMany(project, at, requests);
        if (!outcome.Succeeded) return CommandTextRenderer.Render(outcome, asJson);
        var text = new StringBuilder();
        var next = 0;
        foreach (var (query, bad) in slots)
        {
            var line = new JsonObject { ["query"] = query };
            var answer = bad is null ? outcome.Value![next++] : null;
            var refused = bad ?? answer!.Refusal;
            if (refused is null) line["result"] = answer!.Value;
            else line["refusal"] = new JsonObject { ["code"] = refused.Code, ["message"] = refused.Message };
            text.Append(line.ToJsonString()).Append('\n');
        }
        return new CommandResult(0, text.ToString());
    }

    private static Refusal BadLine(int number, string problem) =>
        new(RefusalCodes.LexiconFindInvalidRequest, FailureReason.InvalidArgument, $"--batch line {number} {problem}.");

    // Standard input is decoded as UTF-8 whatever the console code page is.
    private static string ReadSource(string source)
    {
        if (source != "-") return File.ReadAllText(source);
        using var reader = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
        return reader.ReadToEnd();
    }

    // The request the flags name, or a refusal saying why not; neither means these are not lexicon find words.
    private static (LexiconFindRequest? Request, Refusal? Refusal) Build(string project, IReadOnlyDictionary<string, string> flags)
    {
        if (flags.Keys.Any(name => name is not "project" and not "json" && !Names.Contains(name)) ||
            flags.Any(pair => pair.Value == "true" && pair.Key is not ("affix" or "has-gloss" or "class-restricted" or "json" or "detail")) ||
            !TryBool(flags, "affix", out var affix) || !TryBool(flags, "has-gloss", out var hasGloss) || !TryBool(flags, "detail", out var detail) || !TryBool(flags, "class-restricted", out var classRestricted))
            return (null, null);
        var idFormat = LexiconIdFormat.Canonical;
        if (flags.TryGetValue("id-format", out var format))
        {
            if (format == "guid") idFormat = LexiconIdFormat.Guid;
            else if (format != "canonical")
                return (null, new Refusal(RefusalCodes.LexiconFindInvalidRequest, FailureReason.InvalidArgument, "--id-format must be guid or canonical."));
        }
        var (window, pagingRefusal) = PagingFlags.Read(flags, ResultPaging.DefaultLimit);
        if (pagingRefusal is not null) return (null, pagingRefusal);
        var morphTypes = flags.TryGetValue("morph-type", out var types)
            ? types.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : null;
        return (new LexiconFindRequest(project, flags.GetValueOrDefault("query"),
            flags.GetValueOrDefault("exact"), morphTypes, affix, flags.GetValueOrDefault("category"),
            flags.GetValueOrDefault("headword"), flags.GetValueOrDefault("headword-contains"), hasGloss,
            flags.GetValueOrDefault("form-regex"), flags.GetValueOrDefault("suffix"), flags.GetValueOrDefault("class"),
            flags.GetValueOrDefault("cursor"), window.Limit, idFormat,
            flags.GetValueOrDefault("at"), flags.GetValueOrDefault("environment"), flags.GetValueOrDefault("stem-name"),
            flags.GetValueOrDefault("used-by"), detail == true, classRestricted), null);
    }

    private static CommandResult Refuse(string message, bool asJson) => CommandTextRenderer.Render(
        CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.LexiconFindInvalidRequest, FailureReason.InvalidArgument, message)), asJson);

    private static bool TryBool(IReadOnlyDictionary<string, string> flags, string name, out bool? value)
    {
        value = null;
        if (!flags.TryGetValue(name, out var text)) return true;
        if (text is "true" or "false") { value = text == "true"; return true; }
        return false;
    }

    // One tab-separated line per entry: id, headword, morph type, forms, classes, categories, gloss.
    internal static string RenderPage(JsonObject page)
    {
        var text = new StringBuilder();
        foreach (var node in page["entries"]!.AsArray())
        {
            var entry = node!.AsObject();
            var forms = new[] { entry["lexemeForm"]?.GetValue<string>() }
                .Concat(entry["alternateForms"]!.AsArray().Select(form => form?.GetValue<string>())).Where(form => !string.IsNullOrEmpty(form));
            var classes = entry["stemInflectionClasses"]!.AsArray().Select(item => "stem class " + item!["name"]?.GetValue<string>());
            var categories = entry["categories"]!.AsArray().Select(item => item?.GetValue<string>());
            var gloss = entry["senses"]!.AsArray().Select(sense => sense!["gloss"]?.GetValue<string>()).FirstOrDefault(item => !string.IsNullOrEmpty(item));
            text.Append(string.Join('\t', entry["id"]!.GetValue<string>(), entry["headword"]?.GetValue<string>(),
                entry["morphType"]?.GetValue<string>(), string.Join('|', forms), string.Join('|', classes),
                string.Join('|', categories), gloss)).Append('\n');
        if (entry["allomorphs"] is JsonArray allomorphs)
            foreach (var allomorph in allomorphs.Select(item => item!.AsObject()))
            {
                var classNames = allomorph["inflectionClasses"]!.AsArray().Select(item => item!["name"]?.GetValue<string>()).ToArray();
                var affix = allomorph["kind"]?.GetValue<string>()?.Contains("Affix", StringComparison.Ordinal) == true;
                text.Append("  allomorph\t").Append(allomorph["id"]!.GetValue<string>())
                    .Append('\t').Append(string.Join('|', allomorph["forms"]!.AsObject().Select(pair => pair.Value?.GetValue<string>())))
                    .Append("\tenvironments ").Append(string.Join('|', allomorph["environments"]!.AsArray().Select(env => env?.GetValue<string>())))
                    .Append(affix ? "\tinflection classes " + (classNames.Length == 0 ? "no inflection class" : string.Join('|', classNames)) : "")
                    .Append(allomorph["stemName"] is { } stemName ? "\tstem name " + stemName.GetValue<string>() : "").Append('\n');
            }
        }
        text.Append(CultureInfo.InvariantCulture, $"# {page["showing"]!.GetValue<string>()}\n");
        return text.ToString();
    }
}
