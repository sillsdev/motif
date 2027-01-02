using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Where a subject read writes its rows: a file in one format, never a group.</summary>
/// <param name="Path">The file to write.</param>
/// <param name="Format">tsv, jsonl or words.</param>
/// <param name="Force">Whether an existing file is replaced.</param>
/// <param name="Limit">The most rows the file holds when <c>--limit</c> was given, counted from the cursor; with none the file holds every row from the cursor on.</param>
public sealed record SubjectOut(string Path, string Format, bool Force, int? Limit = null);

/// <summary>A subject query planned and run: its plan and every row it matched.</summary>
internal sealed record SubjectEvaluation(SubjectPlan Plan, SubjectResult Result, IReadOnlyCollection<string> CodePointSystems);

/// <summary>Runs a subject read against an open grammar state; every verb and tool that reads a subject goes through here.</summary>
public static class SubjectRunner
{
    internal static readonly QueryStateKind[] States = [QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.File];

    /// <summary>Whether <paramref name="at"/> is a state this runner reads; false with the refusal, before any parse is built.</summary>
    internal static bool AtIsRead(string? at, out Refusal? refusal) =>
        TryParseAt(at, "motif query entries --project <fwdata> --at baseline", out _, out refusal);

    private static bool TryParseAt(string? at, string next, [NotNullWhen(true)] out QueryState? state,
        [NotNullWhen(false)] out Refusal? refusal) =>
        QueryState.TryParse("at", string.IsNullOrWhiteSpace(at) ? QueryState.BaselineText : at, States, next, out state, out refusal) &&
        QueryState.TryValidateProposalId("at", state, States, out refusal);

    /// <summary>The refusal a source gets when <paramref name="query"/> lists no allomorphs, null when it does; checked before a parse is built.</summary>
    internal static Refusal? SourceRefusal(SubjectQuery query)
    {
        var subject = ReadSubjects.Find(query.Subject);
        if (subject is null) return null;
        var plan = SubjectEngine.Plan(subject, query);
        if (!plan.Succeeded) return plan.Refusal;
        return subject.Name == ReadSubjects.Entries.Name && plan.Value!.Needed.Any(column => column == "forms" || column.StartsWith("forms@", StringComparison.Ordinal))
            ? null
            : SubjectEngine.RefusalFor(subject, "--in counts the words that parse through each allomorph, and only entries rows with +forms list allomorphs: read entries with --select +forms.",
                "in", [], "motif query entries --project <fwdata> --in corpus:<paths> --select id,headword,+forms");
    }

    /// <summary>The names of the subjects this runner serves.</summary>
    public static IReadOnlyList<string> Names => ReadSubjects.All.Select(subject => subject.Name).ToArray();

    /// <summary>Reads one subject at <paramref name="at"/>.</summary>
    public static CommandOutcome<JsonObject> Run(string? projectPath, string? at, SubjectQuery query, SubjectOut? output, Actor actor,
        CancellationToken cancellationToken = default, AllomorphAttestation? attested = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var outcome = RunMany(projectPath, at, [query], output, actor, cancellationToken, attested);
        return outcome.Succeeded ? outcome.Value![0] : CommandOutcome<JsonObject>.Refused(outcome.Refusal!);
    }

    /// <summary>Answers every query from one open of the state, each with its own outcome, in order.</summary>
    public static CommandOutcome<IReadOnlyList<CommandOutcome<JsonObject>>> RunMany(string? projectPath, string? at,
        IReadOnlyList<SubjectQuery> queries, SubjectOut? output, Actor actor, CancellationToken cancellationToken = default, AllomorphAttestation? attested = null,
        Func<SubjectQuery, string>? cursorKey = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.CheckQueryState(at, projectPath, actor, argument: "at") is { } atRefused)
            return CommandOutcome<IReadOnlyList<CommandOutcome<JsonObject>>>.Refused(atRefused);
        var next = $"motif query {queries.FirstOrDefault()?.Subject ?? "entries"} --project <fwdata> --at baseline";
        if (!TryParseAt(at, next, out var state, out var refusal))
            return CommandOutcome<IReadOnlyList<CommandOutcome<JsonObject>>>.Refused(refusal);
        var projectName = string.IsNullOrWhiteSpace(projectPath) ? null : Path.GetFileNameWithoutExtension(projectPath);
        return Open(projectPath, state, (cache, stamp) =>
        {
            // A batch line carries its own cursor, so each line is bound to itself and not to the whole call.
            CommandOutcome<JsonObject> Answer(SubjectQuery query)
            {
                if (cursorKey?.Invoke(query) is not { } key)
                    return Read(cache, query, output, actor, stamp, projectName, attested, projectPath);
                if (!PageCursorBinding.Matches(query.Cursor, key))
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                        "This line's cursor came from a line with another query, so following it would skip rows. " +
                        "Remove the cursor, or repeat the first line exactly and add it."));
                using var bound = PageCursorBinding.Begin(key);
                return Read(cache, query, output, actor, stamp, projectName, attested, projectPath);
            }
            var answers = queries.Select(Answer).ToList();
            return CommandOutcome<IReadOnlyList<CommandOutcome<JsonObject>>>.Success(answers);
        }, cancellationToken);
    }

    private static CommandOutcome<JsonObject> Read(LcmCache cache, SubjectQuery query, SubjectOut? output, Actor actor, Action<JsonObject> stamp, string? projectName,
        AllomorphAttestation? attested, string? projectPath)
    {
        var subject = ReadSubjects.Find(query.Subject);
        if (subject is null)
            return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                $"{query.Subject} is not a subject of motif query here; the subjects are: {string.Join(", ", Names)}.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["allowed"] = RefusalText.JsonArray(Names) }));
        if (subject.Name == ReadSubjects.Readings.Name)
            return SubjectEngine.Refuse<JsonObject>(subject, "readings reads one Trial or Assessment and does not batch: name it with --in trial:<jobId> or --in assessment:<id>.", "batch", [], subject.Example);
        if (subject.Name == ReadSubjects.Affected.Name)
            return SubjectEngine.Refuse<JsonObject>(subject, "affected reads one Proposal and does not batch: name it with --at <proposalId>.", "batch", [], subject.Example);
        if (subject.Name == ReadSubjects.Words.Name)
            return SubjectEngine.Refuse<JsonObject>(subject, "words reads one source and does not batch: give --in and --where.", "batch", [], subject.Example);
        var evaluated = Evaluate(cache, subject, query, projectName, attested, projectPath);
        if (!evaluated.Succeeded) return CommandOutcome<JsonObject>.Refused(evaluated.Refusal!);
        var (plan, result, codePoints) = evaluated.Value!;
        var header = new JsonObject();
        if (attested is { Partial: { } partial } && subject.Name == ReadSubjects.Entries.Name) header["partial"] = partial;
        stamp(header);
        if (attested is not null && subject.Name == ReadSubjects.Entries.Name) header["attested"] = attested.Header.DeepClone();
        if (subject.Name is "entries" or "senses" && cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem is { } analysis)
            header["glossWs"] = analysis.Id;
        if (subject.Name == ReadSubjects.Guide.Name && plan.Needed.Any(column => column.StartsWith("pattern", StringComparison.Ordinal)))
            header["patterns"] = GuideSubject.PatternCounts(GuideSubject.IndexOf(cache));
        var notes = SubjectValueCheck.Warnings(cache, subject.Name, query.Where, query.FoldCase) is { Count: > 0 } warnings ? [.. warnings] : new List<string>();
        if (codePoints.Count > 0) notes.Add(FormSegmentation.CodePointWarning(codePoints));
        if (notes.Count > 0) header["warnings"] = new JsonArray([.. notes.Select(warning => (JsonNode)warning)]);
        if (output is null)
        {
            var page = SubjectEngine.Page(plan, result, header);
            return GuideSubject.OverBudget(subject, page) is { } over ? CommandOutcome<JsonObject>.Refused(over) : CommandOutcome<JsonObject>.Success(page);
        }
        return WriteOut(plan, result, output, actor, header);
    }

    /// <summary>Plans and runs one subject query against an open project: the plan and every row it matched, before any page is cut.</summary>
    internal static CommandOutcome<SubjectEvaluation> Evaluate(LcmCache cache, SubjectDescriptor subject, SubjectQuery query,
        string? projectName, AllomorphAttestation? attested, string? projectPath = null)
    {
        query = CanonicalWritingSystems(cache, query);
        var custom = CustomFieldRequests.Resolve(cache, subject, query);
        if (!custom.Succeeded) return CommandOutcome<SubjectEvaluation>.Refused(custom.Refusal!);
        var customColumns = custom.Value!.Columns;
        (subject, query) = (custom.Value.Subject, custom.Value.Query);
        var plan = SubjectEngine.Plan(subject, query);
        if (!plan.Succeeded) return CommandOutcome<SubjectEvaluation>.Refused(plan.Refusal!);
        if (attested is not null && (subject.Name != ReadSubjects.Entries.Name ||
            !plan.Value!.Needed.Any(column => column == "forms" || column.StartsWith("forms@", StringComparison.Ordinal))))
            return SubjectEngine.Refuse<SubjectEvaluation>(subject, "--in counts the words that parse through each allomorph, and only entries rows with +forms list allomorphs: read entries with --select +forms.",
                "in", [], "motif query entries --project <fwdata> --in corpus:<paths> --select id,headword,+forms");
        foreach (var name in plan.Value!.Needed.Where(name => SubjectDescriptor.WritingSystemOf(name) is not null))
        {
            var pronunciation = name.StartsWith("pronunciation@", StringComparison.Ordinal);
            var known = Spellable(cache, pronunciation);
            var missing = SubjectDescriptor.WritingSystemOf(name)!;
            if (known.Contains(missing)) continue;
            var ids = known.Order(StringComparer.Ordinal).ToList();
            return SubjectEngine.Refuse<SubjectEvaluation>(subject, pronunciation
                ? $"{missing} is not a vernacular or pronunciation writing system of the project; pronunciation@<ws> names one of: {string.Join(", ", ids)}."
                : $"{missing} is not a vernacular writing system of the project; form@<ws>, forms@<ws>, lexeme-form@<ws> and citation-form@<ws> name one of: {string.Join(", ", ids)}.",
                "select", ids, $"{subject.Example} --select {(pronunciation ? "pronunciation" : "form")}@{(ids.Count > 0 ? ids[0] : "<ws>")}");
        }
        var isGuide = subject.Name == ReadSubjects.Guide.Name;
        var guides = isGuide || plan.Value!.Needed.Contains(GuideSubject.Column) ? GuideSubject.IndexOf(cache) : null;
        if (guides is not null && GuideSubject.Unknown(guides, query.Where, isGuide ? "id" : GuideSubject.Column) is { } unknown)
            return CommandOutcome<SubjectEvaluation>.Refused(unknown);
        EntryOrigins? origins = null;
        if (subject.Name == ReadSubjects.Entries.Name && plan.Value!.Needed.Contains(EntryOrigins.Column))
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return SubjectEngine.Refuse<SubjectEvaluation>(subject, "origin is joined from the project's applied Receipts, so it needs the project: pass --project.",
                    "select", [], $"{subject.Example} --select id,headword,origin");
            var read = EntryOrigins.Read(projectPath, cache);
            if (!read.Succeeded) return CommandOutcome<SubjectEvaluation>.Refused(read.Refusal!);
            origins = read.Value;
        }
        var codePoints = new SortedSet<string>(StringComparer.Ordinal);
        var rows = isGuide
            ? GuideSubject.Rows(cache, guides!, plan.Value!.Needed, GuideSubject.Named(query.Where, "cites"), GuideSubject.Named(query.Where, "pattern"))
            : SubjectSources.Rows(cache, subject.Name, plan.Value!.Needed, projectName, attested, codePoints, customColumns);
        if (!isGuide && guides is not null) rows = GuideSubject.WithColumn(cache, rows, guides);
        if (origins is not null) rows = origins.WithColumn(rows);
        var result = SubjectEngine.Run(plan.Value, rows);
        if (!result.Succeeded) return CommandOutcome<SubjectEvaluation>.Refused(result.Refusal!);
        return CommandOutcome<SubjectEvaluation>.Success(new SubjectEvaluation(plan.Value!, result.Value!, codePoints));
    }

    // The vernacular writing systems, plus the pronunciation ones for a pronunciation column.
    private static HashSet<string> Spellable(LcmCache cache, bool pronunciation)
    {
        var writing = cache.ServiceLocator.WritingSystems;
        HashSet<string> ids = [.. writing.VernacularWritingSystems.Select(ws => ws.Id)];
        if (pronunciation) ids.UnionWith(writing.CurrentPronunciationWritingSystems.Select(ws => ws.Id));
        return ids;
    }

    // form@TA is the project's ta: ids outside quoted values take the project's spelling.
    private static readonly System.Text.RegularExpressions.Regex WritingSystemColumn = new(@"\b(forms?|lexeme-form|citation-form|pronunciation)@([A-Za-z0-9\-_]+)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static SubjectQuery CanonicalWritingSystems(LcmCache cache, SubjectQuery query)
    {
        var known = Spellable(cache, true).ToList();
        string? Fix(string? text, bool quoted)
        {
            if (text is null || !text.Contains('@')) return text;
            string Spell(string part) => WritingSystemColumn.Replace(part, match =>
                known.FirstOrDefault(id => string.Equals(id, match.Groups[2].Value, StringComparison.OrdinalIgnoreCase)) is { } id ? $"{match.Groups[1].Value}@{id}" : match.Value);
            if (!quoted) return Spell(text);
            var parts = text.Split('"');
            for (var i = 0; i < parts.Length; i += 2) parts[i] = Spell(parts[i]);
            return string.Join('"', parts);
        }
        return query with
        {
            Where = Fix(query.Where, true), Select = Fix(query.Select, false), Having = Fix(query.Having, true), Sort = Fix(query.Sort, false),
            Group = query.Group?.Select(name => Fix(name, false)!).ToList(),
        };
    }

    internal static CommandOutcome<JsonObject> WriteOut(SubjectPlan plan, SubjectResult result, SubjectOut output, Actor actor, JsonObject header)
    {
        if (plan.Group.Count > 0)
            return SubjectEngine.Refuse<JsonObject>(plan.Subject, "--out writes rows, never groups; drop --group, or read the groups without --out.", "out", [], plan.Subject.Example + " --out rows.tsv");
        if (output.Format is not ("tsv" or "jsonl" or "words"))
            return SubjectEngine.Refuse<JsonObject>(plan.Subject, $"--format is tsv, jsonl or words, not {output.Format}.", "format", ["tsv", "jsonl", "words"], plan.Subject.Example + " --out rows.tsv --format tsv");
        if (File.Exists(output.Path) && !output.Force)
            return SubjectEngine.Refuse<JsonObject>(plan.Subject, $"{output.Path} exists; add --force to replace it.", "out", [], plan.Subject.Example + $" --out {output.Path} --force");
        if (SubjectFiles.Guard(output.Path, output.Force, null, actor) is { } confined) return CommandOutcome<JsonObject>.Refused(confined);
        var kept = result.Rows.Skip(plan.Offset).Take(output.Limit ?? int.MaxValue).ToList();
        if (!SubjectFiles.TryWriteStream(output.Path, output.Force, null, actor, writer =>
            {
                WriteRows(writer, plan, kept, output.Format);
            }, out var sha256, out var error))
            return SubjectEngine.Refuse<JsonObject>(plan.Subject, error, "out", [], plan.Subject.Example);
        header["subject"] = plan.Subject.Name;
        header["total"] = result.Total;
        header["out"] = SubjectFiles.Receipt(output.Path, output.Format, kept.Count, sha256);
        if (plan.Offset + kept.Count < result.Rows.Count) header["nextCursor"] = ResultPaging.Cursor(plan.Offset + kept.Count);
        return CommandOutcome<JsonObject>.Success(header);
    }

    /// <summary>Writes the header (tsv) and each row to <paramref name="writer"/> one row at a time, never joining rows into one string.</summary>
    internal static void WriteRows(TextWriter writer, SubjectPlan plan, IEnumerable<SubjectRow> rows, string format)
    {
        if (format == "tsv") { writer.Write(string.Join('\t', plan.Select.Select(column => column.Key))); writer.Write('\n'); }
        foreach (var row in rows)
        {
            var json = SubjectEngine.RowJson(plan, row);
            writer.Write(format == "jsonl"
                ? RawJson(json)
                : string.Join('\t', plan.Select.Select(column => Cell(json[column.Key], format == "words" ? ',' : ';'))));
            writer.Write('\n');
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions RawOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Compact JSON for a file, with the text as written and never <c>\uXXXX</c>.</summary>
    internal static string RawJson(JsonNode node) => node.ToJsonString(RawOptions);

    // A cell is the value as text; a list joins with ';' and an object by its name, so a row stays one line.
    internal static string Cell(JsonNode? node, char list = ';') => (node switch
    {
        null => "",
        JsonArray array => string.Join(list, array.Select(item => Cell(item, list))),
        JsonObject obj => obj["name"] is { } name ? Cell(name) : obj["id"] is { } id ? Cell(id) : RawJson(obj),
        JsonValue value => value.TryGetValue<string>(out var s) ? s : RawJson(value),
        _ => RawJson(node),
    }).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    private static CommandOutcome<T> Open<T>(string? projectPath, QueryState state, Func<LcmCache, Action<JsonObject>, CommandOutcome<T>> use,
        CancellationToken cancellationToken) where T : class
    {
        if (state.Kind == QueryStateKind.File)
        {
            if (!File.Exists(state.Value))
                return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused, $"{state.Value} is not a file."));
            using var file = BaselineReadCache.Open(state.Value);
            return use(file.Cache, header => header["at"] = state.ToString());
        }
        return ProjectStoreCommand.ReadExisting(projectPath ?? "",
            CommandOutcome<T>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                BaselineAdvice.Missing("There is no Baseline to read.", projectPath ?? ""))),
            (database, project) =>
            {
                if (state.Kind == QueryStateKind.Proposal)
                {
                    var traced = TracedGrammar.Resolve(database, project, state.Value, cancellationToken);
                    if (!traced.Succeeded) return CommandOutcome<T>.Refused(traced.Refusal!);
                    using var after = traced.Value!;
                    using var trial = BaselineReadCache.Open(after.FwDataPath);
                    return use(trial.Cache, header =>
                    {
                        header["at"] = after.TracedAgainst;
                        header["atLabel"] = after.BuiltFrom;
                    });
                }
                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null)
                    return CommandOutcome<T>.Refused(BaselineAdvice.Unavailable(database, project,
                        RefusalCodes.QueryStateUnavailable, "The project has no Baseline yet."));
                if (!File.Exists(baseline.FwDataPath))
                    return CommandOutcome<T>.Refused(BaselineAdvice.BusyIfCapturing(database, project)
                        ?? new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                            "The current Baseline file is missing. Capture a new Baseline before reading."));
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                return use(reader.Cache, header =>
                {
                    header["at"] = "baseline";
                    header["source"] = ProjectionJson.ToNode(new BaselineReadSource(baseline.Token, baseline.SourceLastWriteUtc, baseline.PublishedUtc));
                });
            });
    }
}

/// <summary>The row readers of the subjects, by name.</summary>
internal static class SubjectSources
{
    // Empty: it runs after the last row so the writing systems read as code points are known.
    private static IEnumerable<SubjectRow> Noted(LexiconSubjectReaders readers, ISet<string>? codePoints)
    {
        codePoints?.UnionWith(readers.CodePointSystems);
        yield break;
    }

    public static IEnumerable<SubjectRow> Rows(LcmCache cache, string subject, IReadOnlySet<string> needed, string? projectName = null,
        AllomorphAttestation? attested = null, ISet<string>? codePoints = null, IReadOnlyList<CustomColumn>? custom = null)
    {
        var readers = new LexiconSubjectReaders(cache, attested) { Custom = custom ?? [] };
        return subject switch
        {
            "entries" => readers.Entries(needed).Concat(Noted(readers, codePoints)),
            "msas" => readers.Msas(needed),
            "senses" => readers.Senses(needed),
            "objects" => new GrammarObjectSubjectReaders(cache, projectName).Objects(needed),
            "uses" => new GrammarObjectSubjectReaders(cache).Uses(needed),
            "lexical-relation-types" => new LexicalRelationSubjectReaders(cache).Types(needed),
            "lexical-relations" => new LexicalRelationSubjectReaders(cache).Relations(needed),
            _ => throw new ArgumentOutOfRangeException(nameof(subject), subject, null),
        };
    }
}
