using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Mcp;

/// <summary>The subjects of <c>motif_query</c>: entries, msas, senses, objects, uses, readings, affected, words and guide, read by the one runner the CLI uses.</summary>
internal static class SubjectQueryTool
{
    /// <summary>Whether <paramref name="from"/> names a subject of this reader.</summary>
    internal static bool Handles(string? from) => from is not null && ReadSubjects.Find(from) is not null;

    /// <summary>The names of every subject, for the <c>from</c> enum.</summary>
    internal static string[] Names => [.. ReadSubjects.All.Select(subject => subject.Name)];

    /// <summary>The <c>where</c> argument: an expression for a subject, or the selector list of the older sources.</summary>
    internal static JsonObject WhereSchema(JsonObject selectors) => new()
    {
        ["description"] = "A where expression over the subject's columns (" + ReadSubjects.NameList() + "), such as \"morph-type is suffix and class has Class1\"; an id list is \"id in <id>,<id>\"; for forms, wordforms, a list of ANDed selectors.",
        ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, selectors),
    };

    /// <summary>The arguments only subjects read, appended to the schema of <c>motif_query</c>.</summary>
    internal static (string, JsonObject, bool)[] Arguments() =>
    [
        ("select", Schema.String("Subjects: columns and presets; \"a,b\" replaces the default columns and \"+senses\" adds a preset."), false),
        ("having", Schema.String("Subjects: an expression over count and the group columns that keeps groups."), false),
        ("limit", Schema.Integer("Subjects: exactly this many rows or groups per page; omit it and the page fills the 8 KB budget.", 1, 200), false),
        ("cursor", Schema.String("Subjects: the next_cursor a previous page returned."), false),
        ("out", Schema.String("Subjects: a file to write the matched rows to instead of returning them: every row, or only the page limit and cursor name when you give either."), false),
        ("format", Schema.String("Subjects: the format of out; words writes the selected columns tab-joined with no header line; export (words, needs at) writes the readings of every word with each morph's ids and identity digests under a header naming the build and grammar digest, for a later build to compare with vs export:<file>.", "tsv", "jsonl", "words", "export"), false),
        ("force", Schema.Boolean("Subjects: let out replace an existing file."), false),
        ("fold_case", Schema.Boolean("Subjects: is, not, in and has ignore case."), false),
        ("in", Schema.String("readings: the Trial whose Reading changes are read, trial:<jobId>, or a stored Assessment whose saved readings are read without running a parser, assessment:<id>. words: the word source, corpus:<paths>, file:<words>, texts or examples (the lexicon example sentences, split by the writing system rather than read as wordforms like texts, and in no Affected Set). entries: the same source, read once with at; with +forms each allomorph gains attested {types, tokens, onlyViaTypes, onlyViaTokens}, the word types and tokens whose readings use it and whose every reading does."), false),
        ("twin", Schema.Array("words: templates that rewrite each match of the where's form ~ regex from its groups, such as $1ில்; the twin columns describe the results.", new JsonObject { ["type"] = "string" }), false),
        ("no_wait", Schema.Boolean("words: refuse at once, naming the holder, when another query is building the parse index this one needs."), false),
        ("no_parse", Schema.Boolean("words: answer only from saved readings (cached parse indexes and matching Assessments) and never run PanGloss; refuse with query.parse-index-cold if any word is missing."), false),
        ("dictionary", Schema.String("words: a UTF-8 TSV (headword<TAB>meaning) or JSONL ({\"headword\",\"meaning\"}) file read in place for the dictionary-meaning column."), false),
        ("sample", Schema.String("words: n or n:seed; keep that many matching words, chosen by the seed and not by frequency."), false),
        ("signature", Schema.String("words, with vs: what a reading's signature names each morph by. allomorphs (the default) names the allomorph id, so folding two allomorphs into one reads as a change; morphs names the entry, MSA, inflection type and surface text, so a neutral allomorph merge reads as no change.", "allomorphs", "morphs"), false),
        ("pair", Schema.String("words: suffix or prefix reads the pairs of source words that differ only by an affix (a base, and base+X or X+base) instead of the words, with no grammar; group x (the default) answers per differing part with its bases, tokens and examples, group base per base with the Xs it takes; examples lists n example pairs per X."), false),
        ("x", Schema.String("words, with pair: a regular expression the whole differing part must match (non-backtracking)."), false),
        ("with", Schema.String("words, with pair: comma-separated literal Xs a base must all take."), false),
        ("max_x", Schema.Integer("words, with pair: the longest differing part in segments. Default 4.", 1, 12), false),
        ("segments", Schema.String("words, with pair: a file of multi-character graphemes such as ng ny ch; the longest match wins."), false),
        ("split_hyphens", Schema.Boolean("words, with pair: split running text at hyphens between letters."), false),
        ("affected", Schema.Boolean("guide, with at a Proposal id: list only the sections the Proposal affects, with reason and via; vs is baseline or absent."), false),
        ("budget_ms", Schema.Integer("affected: the whole time the set may take, in milliseconds, over the slot wait, both screens and the row read. Default is the project's [parser] affected-budget-ms, else 1800000 (30 minutes); at most 86400000 (24 hours). Past it the set is the whole corpus, labelled screen-unavailable:budget or screen-unavailable:budget-slots.", 1, SIL.Motif.Host.Config.ProjectConfiguration.AffectedBudgetMaximumMs), false),
        ("scope", Schema.String("affected: auto (default) screens only when the last screen cost less than half of parsing the words, and says which way it went in screenCost; affected screens whatever it costs; all never screens and takes every word.", "auto", "affected", "all"), false),
        ("expect_loss", Schema.String("words, with vs: a file of the words meant to lose every reading, read as the Trial's expect-loss. The answer gains an expectations block: counts of lost, changed and doubled words, which are declared, the declared words that did not change, and the first undeclared words with tokens; met is false when one is undeclared (the CLI exits 6 then)."), false),
        ("expect_changed", Schema.String("words, with vs: a file of the words whose readings are meant to change: any change to a word that parsed before except a loss or a second reading (readings-changed, more-readings, fewer-readings, msa-retarget, features-changed); gained words need no declaration."), false),
        ("expect_gold_doubled", Schema.String("words, with vs: a file of word, tab, reason lines for the words meant to gain a second reading, read as the Trial's expect-gold-doubled; judged into the expectations block."), false),
        ("max_words", Schema.String("words, entries with in: most words to parse, or 'all'. Without it a file: list is parsed completely and other sources take [parser] max-words, default 1000. A cut answer has partial and no totals. A large named list is parsed inside the call, at the parser's speed: run a very large list from the command line."), false),
        ("batch", Schema.Array("Subjects: many questions answered from one open of the state; give it with from, at and in only. Each item is an object keyed by subject, where, select, group, having, examples, sort, limit and cursor.", new JsonObject { ["type"] = "object" }), false),
        ("schema", Schema.Boolean("Return the columns, presets and default select of the subject named by from, or the query document schema when from is absent."), false),
    ];

    /// <summary>The schema of <c>motif_query</c> with the subject-only arguments added.</summary>
    internal static JsonObject Extend(JsonObject schema)
    {
        var properties = schema["properties"]!.AsObject();
        foreach (var (name, argument, _) in Arguments()) properties[name] = argument;
        return schema;
    }

    internal static ToolOutcome Run(ServerContext context, ToolArgs args, CancellationToken cancellation)
    {
        var subject = args.Required("from");
        if (args.Flag("schema")) return ToolOutcome.Ok(SubjectSchema.Describe(ReadSubjects.Find(subject)!));
        if (args.Has("batch"))
        {
            var input = args.Copy();
            input.Remove("project");
            if (input.Select(pair => pair.Key).Except(["from", "at", "in", "batch"]).FirstOrDefault() is { } other)
                throw new ToolArgumentException("tool.invalid-argument", $"batch goes with from, at and in only; '{Schema.Snake(other)}' belongs inside each item.");
            if (input["batch"] is not JsonArray items)
                throw new ToolArgumentException("tool.invalid-argument", "Argument 'batch' must be an array of objects.");
            var slots = items.Select((item, index) => item is JsonObject line
                ? SubjectQueryCommand.ParseBatchLine(index + 1, line.ToJsonString(), subject)
                : SubjectQueryCommand.ParseBatchLine(index + 1, "[]", subject)).ToList();
            var batch = SubjectQueryCommand.RunBatch(context.ProjectPath, args.Optional("at"), slots, context.Actor, cancellation, args.Optional("in"));
            if (batch.Succeeded)
                foreach (var line in batch.Value!) NameMaxWords(line);
            return batch.Succeeded
                ? ToolOutcome.Ok(new JsonArray([.. batch.Value!.Select(line => (JsonNode)line)]))
                : ToolOutcome.Refused(batch.Refusal!);
        }
        var group = args.Copy()["group"] switch
        {
            JsonArray array => string.Join(',', array.Select(item => item!.GetValue<string>())),
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => null,
        };
        int? limit = args.Copy()["limit"] is { } limitNode ? limitNode.GetValue<int>() : null;
        var examples = args.Copy()["examples"] is { } examplesNode ? examplesNode.GetValue<int>() : 0;
        var request = new SubjectQueryRequest(context.ProjectPath, subject, args.Optional("at"), args.Optional("where"), args.Optional("select"),
            group, args.Optional("having"), examples, args.Optional("sort"), limit, args.Optional("cursor"), args.Optional("out"),
            args.Optional("format"), args.Flag("force"), args.Flag("fold_case"), args.Optional("in"), args.Optional("vs"),
            args.Copy()["twin"] switch
            {
                JsonArray templates => [.. templates.Select(item => item!.GetValue<string>())],
                JsonValue value when value.TryGetValue<string>(out var template) => [template],
                _ => null,
            }, args.Flag("no_wait"), args.Optional("sample"), args.Optional("signature"),
            args.Optional("pair"), args.Optional("x"), args.Optional("with"), args.Copy()["max_x"] is { } maxXNode ? maxXNode.GetValue<int>() : null,
            args.Optional("segments"), args.Flag("split_hyphens"), args.Flag("affected"),
            args.Copy()["budget_ms"] is { } budgetNode ? budgetNode.GetValue<long>() : null,
            args.Optional("expect_loss"), args.Optional("expect_changed"), args.Optional("expect_gold_doubled"),
            args.Optional("scope"), args.Optional("max_words"), args.Flag("no_parse"), args.Optional("dictionary"));
        var outcome = SubjectQueryCommand.Run(request, context.Actor, cancellation);
        if (outcome.Succeeded) NameMaxWords(outcome.Value);
        return ToolOutcome.From(outcome, outcome.Succeeded ? MoreRows(outcome.Value!) : null);
    }

    /// <summary>Rewrites every <c>partial</c> line below <paramref name="node"/> to name the argument this tool takes.</summary>
    internal static void NameMaxWords(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array) NameMaxWords(item);
        if (node is not JsonObject block) return;
        foreach (var (key, value) in block.ToList())
            if (key == "partial" && value is JsonValue line && line.TryGetValue<string>(out var text))
                block[key] = text.Replace("--max-words all", "max_words=all", StringComparison.Ordinal);
            else NameMaxWords(value);
    }

    /// <summary>The line that says a page stopped before the last row and how to read the rest; null when the page holds every row.</summary>
    internal static string? MoreRows(JsonObject answer) =>
        answer["nextCursor"] is { } cursor
            ? (answer["total"] is { } total ? $"This page is not the last of {total} matched. " : "This page is not the last. ") +
              $"Call motif_query again with the same arguments and cursor={cursor}, or add out=<file> to write every row."
            : null;
}
