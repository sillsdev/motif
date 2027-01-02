using System.Globalization;
using SIL.Motif.Host;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The one read of a subject; the CLI's <c>query &lt;subject&gt;</c> and the MCP tool <c>motif_query</c> both run it.</summary>
public static class SubjectQueryCommand
{
    private static readonly string[] BatchKeys = ["subject", "where", "select", "group", "having", "examples", "sort", "limit", "cursor"];

    /// <summary>The subject of <paramref name="request"/> read once.</summary>
    public static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, Actor actor, CancellationToken cancellationToken = default,
        Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.CheckQueryState(request.At, request.ProjectPath, actor, argument: "at") is { } atRefused)
            return CommandOutcome<JsonObject>.Refused(atRefused);
        if (ReadFileGuard.CheckQueryState(request.Vs, request.ProjectPath, actor, argument: "vs") is { } vsRefused)
            return CommandOutcome<JsonObject>.Refused(vsRefused);
        if (ReadFileGuard.CheckWordSource(request.In, request.ProjectPath, actor, argument: "in") is { } inRefused)
            return CommandOutcome<JsonObject>.Refused(inRefused);
        if (ReadFileGuard.Check(request.Segments, request.ProjectPath, actor, argument: "segments") is { } segRefused)
            return CommandOutcome<JsonObject>.Refused(segRefused);
        if (ReadFileGuard.Check(request.ExpectLoss, request.ProjectPath, actor, argument: "expect_loss") is { } lossRefused)
            return CommandOutcome<JsonObject>.Refused(lossRefused);
        if (ReadFileGuard.Check(request.ExpectChanged, request.ProjectPath, actor, argument: "expect_changed") is { } changedRefused)
            return CommandOutcome<JsonObject>.Refused(changedRefused);
        if (ReadFileGuard.Check(request.ExpectGoldDoubled, request.ProjectPath, actor, argument: "expect_gold_doubled") is { } doubledRefused)
            return CommandOutcome<JsonObject>.Refused(doubledRefused);
        if (ReadFileGuard.Check(request.Dictionary, request.ProjectPath, actor, argument: "dictionary") is { } dictionaryRefused)
            return CommandOutcome<JsonObject>.Refused(dictionaryRefused);
        if (request.Out is { } target && target is not ("true" or "") && OutFileGuard.Check(target, request.Force, request.ProjectPath, actor) is { } unwritable)
            return CommandOutcome<JsonObject>.Refused(unwritable);
        var output = request.Out is null ? null : new SubjectOut(request.Out, request.Format ?? "tsv", request.Force, request.Limit);
        if (request.Out is null && (request.Format is not null || request.Force))
            return Refuse(request.Subject, "--format and --force go with --out.", "out");
        var isReadings = request.Subject == ReadSubjects.Readings.Name;
        var isWords = request.Subject == ReadSubjects.Words.Name;
        var isEntries = request.Subject == ReadSubjects.Entries.Name;
        var isGuide = request.Subject == ReadSubjects.Guide.Name;
        if (request.Affected && !isGuide)
            return Refuse(request.Subject, $"--affected is read by guide only, not by {request.Subject}.", "affected");
        if (!isReadings && !isWords && !(isGuide && request.Affected) && request.Vs is not null)
            return Refuse(request.Subject, $"--vs is read by readings and words (and guide with --affected) only, not by {request.Subject}.", "vs");
        if (!isReadings && !isWords && !isEntries && request.In is not null)
            return Refuse(request.Subject, $"--in is read by readings, words and entries (a source whose parse counts each allomorph) only, not by {request.Subject}.", "in");
        if (isEntries && request.MaxWords is not null && string.IsNullOrWhiteSpace(request.In))
            return Refuse(request.Subject, "--max-words limits the words --in parses: add --in file:<words>, corpus:<paths> or texts, or drop --max-words.", "max-words");
        if (request.Scope is not null && request.Subject != ReadSubjects.Affected.Name)
            return Refuse(request.Subject, $"--scope is read by affected only, not by {request.Subject}.", "scope");
        if (!isWords && (request.Twin is { Count: > 0 } || request.NoWait || request.NoParse || request.Sample is not null || request.Dictionary is not null))
            return Refuse(request.Subject, $"--twin, --no-wait, --no-parse, --sample and --dictionary are read by words only, not by {request.Subject}.", request.Twin is { Count: > 0 } ? "twin" : request.NoWait ? "no-wait" : request.NoParse ? "no-parse" : request.Dictionary is not null ? "dictionary" : "sample");
        if (request.Dictionary is not null && string.IsNullOrWhiteSpace(request.Dictionary))
            return Refuse(request.Subject, "--dictionary names a file; the value is blank.", "dictionary");
        if (request.Signature is not null && !isWords)
            return Refuse(request.Subject, $"--signature is read by words only, not by {request.Subject}.", "signature");
        if (!SIL.Motif.Contract.Query.Readings.SignatureForms.TryParse(request.Signature, out _))
            return Refuse(request.Subject, $"--signature is {string.Join(" or ", SIL.Motif.Contract.Query.Readings.SignatureForms.Names)}, not {request.Signature}.", "signature");
        if (request.Signature is not null && request.Vs is null)
            return Refuse(request.Subject, "--signature names what --vs compares readings by, so it needs --vs.", "signature");
        var expectFlag = request.ExpectLoss is not null ? "expect-loss" : request.ExpectChanged is not null ? "expect-changed" : request.ExpectGoldDoubled is not null ? "expect-gold-doubled" : null;
        if (expectFlag is not null && !isWords)
            return Refuse(request.Subject, $"--expect-loss, --expect-changed and --expect-gold-doubled are read by words only, not by {request.Subject}.", expectFlag);
        if (expectFlag is not null && request.Vs is null)
            return Refuse(request.Subject, $"--{expectFlag} judges the change from --vs to --at, so it needs --vs.", expectFlag);
        var blankExpect = new[] { ("expect-loss", request.ExpectLoss), ("expect-changed", request.ExpectChanged), ("expect-gold-doubled", request.ExpectGoldDoubled) }
            .FirstOrDefault(flag => flag.Item2 is not null && string.IsNullOrWhiteSpace(flag.Item2));
        if (blankExpect.Item1 is not null)
            return Refuse(request.Subject, $"--{blankExpect.Item1} names a file; the value is blank.", blankExpect.Item1);
        if (expectFlag is not null && (!string.IsNullOrWhiteSpace(request.Where) || request.Sample is not null || request.FoldCase))
            return Refuse(request.Subject, "--expect-loss, --expect-changed and --expect-gold-doubled need the whole word list: drop --where, --sample and --fold-case, so a narrowed read cannot pass.",
                !string.IsNullOrWhiteSpace(request.Where) ? "where" : request.Sample is not null ? "sample" : "fold-case");
        if (expectFlag is not null && request.Pair is not null)
            return Refuse(request.Subject, $"--{expectFlag} judges words, and --pair reads pairs of them.", expectFlag);
        var pairFlag = request.X is not null ? "x" : request.With is not null ? "with" : request.MaxX is not null ? "max-x"
            : request.Segments is not null ? "segments" : request.SplitHyphens ? "split-hyphens" : null;
        if (request.Pair is not null && !isWords)
            return Refuse(request.Subject, $"--pair is read by words only, not by {request.Subject}.", "pair");
        if (request.Pair is null && pairFlag is not null)
            return Refuse(request.Subject, $"--{pairFlag} narrows the pairs of --pair suffix|prefix, so it needs --pair on words.", pairFlag);
        if (isWords && request.Pair is not null) return WordsSubject.RunPairs(request, output, actor);
        if (isWords) return WordsSubject.Run(request, output, actor, cancellationToken, notice: notice);
        if (isReadings) return ReadingsSubject.Run(request, ToQuery(request), output, actor, cancellationToken);
        if (isGuide && !string.IsNullOrWhiteSpace(request.ProjectPath) && ScriptSpellingLookup.NamesWhereWord(request.Where, "word"))
        {
            var scriptIndex = ScriptSpellingLookup.ReadIndex(request.ProjectPath);
            if (!scriptIndex.Succeeded) return CommandOutcome<JsonObject>.Refused(scriptIndex.Refusal!);
            var resolvedWhere = ScriptSpellingLookup.ResolveWhereWords(scriptIndex.Value!, request.Where, "word");
            if (!resolvedWhere.Succeeded) return CommandOutcome<JsonObject>.Refused(resolvedWhere.Refusal!);
            if (resolvedWhere.Value != request.Where) request = request with { Where = resolvedWhere.Value };
        }
        if (isGuide && request.Affected) return GuideSubject.RunAffected(request, ToQuery(request), output, actor);
        if (request.Subject == ReadSubjects.Affected.Name) return AffectedSubject.Run(request, ToQuery(request), output, actor, cancellationToken);
        AllomorphAttestation? attested = null;
        if (isEntries && !string.IsNullOrWhiteSpace(request.In))
        {
            if (SubjectRunner.SourceRefusal(ToQuery(request)) is { } noForms) return CommandOutcome<JsonObject>.Refused(noForms);
            if (!SubjectRunner.AtIsRead(request.At, out var refusal)) return CommandOutcome<JsonObject>.Refused(refusal!);
            var counted = AllomorphAttestation.Collect(request.ProjectPath, request.At, request.In!, ReadSubjects.Entries, actor, cancellationToken,
                maxWords: request.MaxWords, cursor: request.Cursor);
            if (!counted.Succeeded) return CommandOutcome<JsonObject>.Refused(counted.Refusal!);
            attested = counted.Value;
        }
        var answered = SubjectRunner.Run(request.ProjectPath, request.At, ToQuery(request), output, actor, cancellationToken, attested);
        if (answered.Succeeded) PageMark.Stamp(answered.Value!, attested?.PageMark);
        return answered;
    }

    /// <summary>The engine's view of a request.</summary>
    public static SubjectQuery ToQuery(SubjectQueryRequest request) => new(request.Subject, request.Where, request.Select,
        SubjectEngine.SplitList(request.Group), request.Having, request.Examples, request.Sort, request.Limit, request.Cursor, request.FoldCase);

    /// <summary>One line of a batch: the line as given, and either the query it names or why it cannot run.</summary>
    public sealed record BatchSlot(JsonNode Query, SubjectQuery? Request, Refusal? Bad);

    /// <summary>Reads batch line <paramref name="number"/>: one JSON object keyed by the column flags, with <paramref name="subject"/> as the default subject.</summary>
    public static BatchSlot ParseBatchLine(int number, string line, string subject)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(line); }
        catch (JsonException) { return Bad(number, JsonValue.Create(line)!, "is not JSON", subject); }
        if (node is not JsonObject query) return Bad(number, node ?? JsonValue.Create(line)!, "is not a JSON object", subject);
        var unknown = query.Select(pair => pair.Key).Where(key => !BatchKeys.Contains(key)).ToArray();
        if (unknown.Length > 0) return Bad(number, query, $"names {string.Join(", ", unknown)}, which {(unknown.Length == 1 ? "is" : "are")} not a batch key ({string.Join(", ", BatchKeys)})", subject);
        try
        {
            string? Text(string key) => query[key] is null ? null : query[key]!.GetValue<string>();
            int Number(string key, int fallback) => query[key] is null ? fallback : query[key]!.GetValue<int>();
            var group = query["group"] switch
            {
                null => (IReadOnlyList<string>)[],
                JsonArray array => [.. array.Select(item => item!.GetValue<string>())],
                var other => SubjectEngine.SplitList(other.GetValue<string>()),
            };
            return new BatchSlot(query, new SubjectQuery(Text("subject") ?? subject, Text("where"), Text("select"), group, Text("having"),
                Number("examples", 0), Text("sort"), query["limit"] is null ? (int?)null : query["limit"]!.GetValue<int>(), Text("cursor")), null);
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            return Bad(number, query, "has a value of the wrong type", subject);
        }
    }

    /// <summary>
    /// Answers every slot from one open of the state: one object per slot, in order, holding <c>query</c> and either <c>result</c>
    /// or <c>refusal</c>. A bad line is answered in place and the batch goes on.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<JsonObject>> RunBatch(string? projectPath, string? at, IReadOnlyList<BatchSlot> slots, Actor actor,
        CancellationToken cancellationToken = default, string? source = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.CheckQueryState(at, projectPath, actor, argument: "at") is { } atRefused)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(atRefused);
        if (ReadFileGuard.CheckWordSource(source, projectPath, actor, argument: "in") is { } inRefused)
            return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(inRefused);
        var good = slots.Where(slot => slot.Bad is null).Select(slot => slot.Request!).ToList();
        AllomorphAttestation? attested = null;
        if (!string.IsNullOrWhiteSpace(source))
        {
            if (good.Count > 0 && good.Select(SubjectRunner.SourceRefusal).All(found => found is not null))
                return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(good.Select(SubjectRunner.SourceRefusal).First()!);
            if (!SubjectRunner.AtIsRead(at, out var refusal)) return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(refusal!);
            // The counts are read once: only when every line is a later page does that read parse nothing.
            var paged = good.Count > 0 && good.All(query => !string.IsNullOrEmpty(query.Cursor)) ? good[0].Cursor : null;
            var counted = AllomorphAttestation.Collect(projectPath, at, source, ReadSubjects.Entries, actor, cancellationToken, cursor: paged);
            if (!counted.Succeeded) return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(counted.Refusal!);
            attested = counted.Value;
        }
        var outcome = SubjectRunner.RunMany(projectPath, at, good, null, actor, cancellationToken, attested,
            query => BatchLineKey(projectPath, at, source, query));
        if (!outcome.Succeeded) return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(outcome.Refusal!);
        var next = 0;
        var lines = new List<JsonObject>();
        foreach (var slot in slots)
        {
            var line = new JsonObject { ["query"] = slot.Query.DeepClone() };
            var answer = slot.Bad is null ? outcome.Value![next++] : null;
            var refused = slot.Bad ?? answer!.Refusal;
            if (refused is null && attested?.PageMark is { } mark)
            {
                if (!string.IsNullOrEmpty(slot.Request!.Cursor) && ResultPaging.StampOf(slot.Request.Cursor) != mark)
                    refused = PageMark.Changed(null);
                else PageMark.Stamp(answer!.Value!, mark);
            }
            if (refused is null) line["result"] = answer!.Value;
            else line["refusal"] = new JsonObject { ["code"] = refused.Code, ["message"] = refused.Message };
            lines.Add(line);
        }
        return CommandOutcome<IReadOnlyList<JsonObject>>.Success(lines);
    }

    private static string BatchLineKey(string? projectPath, string? at, string? source, SubjectQuery query)
    {
        var arguments = new (string Name, string? Value)[]
        {
            ("project", projectPath), ("at", at ?? "baseline"), ("in", source), ("subject", query.Subject), ("where", query.Where),
            ("select", query.Select), ("group", string.Join(',', query.Group ?? [])), ("having", query.Having),
            ("examples", query.Examples.ToString(CultureInfo.InvariantCulture)), ("sort", query.Sort),
        };
        return PageCursorBinding.KeyOf("batch line",
            arguments.Where(pair => !string.IsNullOrEmpty(pair.Value)).Select(pair => KeyValuePair.Create(pair.Name, pair.Value!)),
            path => MachineScope.FullPath(path));
    }

    private static BatchSlot Bad(int number, JsonNode query, string problem, string subject) => new(query, null,
        SubjectEngine.RefusalFor(ReadSubjects.Find(subject) ?? ReadSubjects.Entries, $"--batch line {number} {problem}.", "batch", BatchKeys, "motif query entries --batch queries.jsonl"));

    private static CommandOutcome<JsonObject> Refuse(string subject, string message, string argument) =>
        SubjectEngine.Refuse<JsonObject>(ReadSubjects.Find(subject) ?? ReadSubjects.Entries, message, argument, [], $"motif query {subject} --project <fwdata>");
}
