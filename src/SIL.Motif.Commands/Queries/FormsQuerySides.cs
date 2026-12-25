using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using System.Text;

namespace SIL.Motif.Commands.Queries;

/// <summary>Runs a forms query over the states <c>--at</c> and <c>--vs</c> name, each read through the same state resolver and parse index corpus forms uses.</summary>
internal static class FormsQuerySides
{
    private sealed record Condition(bool Vs, QueryCondition Inner);

    private sealed record ReadSide(QuerySideState State, IReadOnlyList<QuerySideRow> Rows, IReadOnlyList<string> Graphemes,
        string? UnreadNote, SegmentClasses? Classes = null);

    private const string FormsNext = "motif query forms --at <proposalId> --vs baseline --project <fwdata>";

    private static readonly string[] ParseColumns = [CorpusFormsQuery.ParseStateColumn, QuerySideNames.ParseTokens, CorpusFormsQuery.ReadingsColumn, CorpusFormsQuery.SignatureColumn];

    private static readonly string[] SortColumns =
        ["form", "base", "kind", "entry", "id", "morph-type", "variant-type", "environments", "category", "tokens", .. ParseColumns];

    public static CommandOutcome<FormsQueryResponse> RunAt(FormsQueryRequest request, string? parserPath, IRealizesIndexBuilder? indexBuilder = null, string? cacheRoot = null)
    {
        var query = request.Query;
        if (query.At is null)
            return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                query.Vs is not null ? "--vs compares with --at; give --at too." : "--sort reads one state; give --at (baseline, a Proposal id, trial:<jobId>, file:<fwdata> or retire:<ids>).", NextFacts);
        if (Invalid(query) is { } invalid) return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, invalid, null);
        // A file: state is read in place: no project, no store.
        if (FormsQueryCommand.ReadsFilesOnly(query)) return Run(request, null, parserPath, indexBuilder, cacheRoot);
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            Refuse(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                "The project has no Motif store, so there is no Baseline or Trial to read at."),
            (database, project) => Run(request, project, parserPath, indexBuilder, cacheRoot));
    }

    private static CommandOutcome<FormsQueryResponse> Run(FormsQueryRequest request, ProjectLocator? project, string? parserPath,
        IRealizesIndexBuilder? indexBuilder, string? cacheRoot)
    {
        var query = request.Query;
        var both = query.Vs is not null;
        var conditions = new List<Condition>();
        foreach (var condition in query.Where ?? [])
        {
            var split = Split(condition);
            if (split.Vs && !both)
                return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, $"The selector '{condition.Col}' reads the --vs side; give --vs.");
            conditions.Add(split);
        }
        var sort = ParseSort(query.Sort, both, out var sortError);
        if (sortError is not null) return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, sortError);
        var resolved = CorpusStates.Resolve(request.FwDataPath, query.At, query.Vs, FormsNext, CancellationToken.None);
        if (!resolved.Succeeded) return CommandOutcome<FormsQueryResponse>.Refused(resolved.Refusal!);
        using var states = resolved.Value!;
        if (states.At!.State.Kind == QueryStateKind.Draft)
            return Refuse(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument,
                "A draft: state is an estimate over the Baseline's corpus parse and gives no parse per form; read it with query words --at draft:<name>.", NextFacts);
        try
        {
            var projectFold = query.Fold?.Split(',', StringSplitOptions.TrimEntries).Contains(QueryFold.ProjectToken) == true;
            if (projectFold && project is null)
                return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                    "--fold project reads the project's configured fold, and file: states name no project; give --project <fwdata> with a Motif store, or name the fold set (nfc, case, from>to).", NextFacts);
            var folded = projectFold ? query with { Fold = QueryFold.ResolveProject(query.Fold, FormsQueryCommand.ProjectFold(project!)) } : query;
            var at = Read(QuerySideNames.At, request, states, states.At!, project, parserPath, indexBuilder, cacheRoot);
            var vs = both ? Read(QuerySideNames.Vs, request, states, states.Vs!, project, parserPath, indexBuilder, cacheRoot) : null;
            return Evaluate(folded, at, vs, conditions, sort);
        }
        catch (QueryRefusalException error)
        {
            return CommandOutcome<FormsQueryResponse>.Refused(error.Refusal);
        }
        catch (QueryTooManyGroupsException error)
        {
            return Refuse(RefusalCodes.QueryTooManyGroups, FailureReason.InvalidArgument, error.Message);
        }
        catch (QueryMixedUnitsException error)
        {
            return Refuse(RefusalCodes.QueryMixedUnits, FailureReason.InvalidArgument, error.Message);
        }
        catch (ArgumentException error)
        {
            return Refuse(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument, error.Message);
        }
    }

    private static string? Invalid(QueryRecord query)
    {
        if (query.Filter is not null)
            return "--at takes a conjunction of is, not, in, has, <, > and ~ selectors; or, not and the other v2 ops read the latest Trial.";
        if (query.From != QuerySources.Forms)
            return "--at reads the forms source; stems, uses and objects read the latest Trial's evidence.";
        if (query.Change is not null || query.Score is { Count: > 0 } || query.Evidence || query.Members is { Count: > 0 } ||
            query.Context is { Count: > 0 } || query.Exceptions is { Count: > 0 } || query.Unit is not null)
            return "--at reads rows; it does not combine with the hypothesis scorer fields.";
        if (query.Vs is not null && (query.Group.Count > 0 || query.Distinct is not null || query.Ids))
            return "--vs lists rows; grouping, --distinct and --ids belong to a single state.";
        return null;
    }

    private static string Cost(double? seconds) => seconds is { } built and > 0 ? $"; building the parse index took {built:N1} s" : "; its parse index was already cached";

    // A state's parse is its grammar's own parse index, the one corpus forms reads.
    private static ReadSide Read(string name, FormsQueryRequest request, CorpusStates states, CorpusStates.StateSide side, ProjectLocator? project,
        string? parserPath, IRealizesIndexBuilder? indexBuilder, string? cacheRoot)
    {
        SideCacheReader.Side read;
        using (var reader = BaselineReadCache.Open(side.Path)) read = SideCacheReader.Read(reader.Cache);
        var words = read.Rows.Where(row => row.IsWord).Select(row => row.Form.Form.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal).ToList();
        ParsedReadings? parsed = null;
        double? spent = null;
        string? unread = null;
        var catalog = MorphCatalog.Load(side.State.Kind == QueryStateKind.File ? null : request.FwDataPath, side.Path, out var catalogFailure);
        var retire = side.Retire is { Count: > 0 } ids ? Targets(ids, catalog, catalogFailure) : [];
        if (words.Count > 0)
        {
            ParseIndexAt built;
            try
            {
                var trial = states.TrialIds.TryGetValue(name, out var frozenBy) ? "trial:" + frozenBy : null;
                built = RealizesParseIndexCache.GetOrBuild(cacheRoot ?? RealizesParseIndexCache.DefaultRoot, side.Path, words,
                    indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, ParseReadLimits.For(request.FwDataPath, trial, parserPath)),
                    _ => { }, CancellationToken.None, project?.FullFwDataPath,
                    vernacularWritingSystem: catalog?.VernacularWritingSystem);
            }
            catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed(failed.Message); }
            parsed = new ParsedReadings(built.Index, catalog);
            spent = built.Built ? built.Seconds : null;
            unread = built.Note;
        }
        var rows = read.Rows.Select(row => new QuerySideRow(row.Form, ParseOf(row, parsed, retire))).ToList();
        var note = states.Notes.First(item => item.Flag == name);
        states.TrialIds.TryGetValue(name, out var trialId);
        var cost = "its parse columns are this grammar's own parse of the project's words" + Cost(spent) + (unread is null ? "" : "; " + unread);
        return new ReadSide(new QuerySideState(name, QuerySideNames.Ready, note.State, trialId, note.Label, note.Note is null ? cost : note.Note + "; " + cost), rows, read.Graphemes, unread, read.Classes);
    }

    private static RowParse ParseOf(SideCacheReader.SideForm row, ParsedReadings? parsed, IReadOnlyList<ReadingTarget> retire)
    {
        if (!row.IsWord) return RowParse.Of(row.Form.Form, null);
        if (parsed?.Get(row.Form.Form.Normalize(NormalizationForm.FormC)) is not { } word)
            return RowParse.Of(row.Form.Form, new WordReadings(ReadingStates.Failed, []));
        var kept = retire.Count == 0 ? word.Readings
            : [.. word.Readings.Where(reading => !reading.Morphs.Any(morph => retire.Any(target => target.Matches(morph))))];
        var state = kept.Count == 0 && word.Readings.Count > 0 ? ReadingStates.None : word.State;
        return new RowParse(state, RowParse.SurfaceOf(row.Form.Form), kept);
    }

    private static List<ReadingTarget> Targets(IReadOnlyList<string> ids, MorphCatalog? catalog, string? failure)
    {
        var targets = new List<ReadingTarget>();
        foreach (var text in ids)
        {
            ReadingTarget target;
            if (ReadingTarget.TryParse(text, out var parsed)) target = parsed;
            else if (FormsMorphemeResolver.TryGuid(text, out var guid)) target = new ReadingTarget("id", guid);
            else throw new QueryRefusalException(new Refusal(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument,
                $"--at retire: takes entry:<id>, msa:<id> or form:<id>, or a bare id, not '{text}'."));
            if (target.Kind == "id" && catalog?.HasEntry(target.Id) == true) target = target with { Kind = "entry" };
            if (target.Kind == "entry" && catalog is null) throw ReadingsRefusals.NeedsProject(target, failure);
            targets.Add(target);
        }
        return targets;
    }

    private static Condition Split(QueryCondition condition) =>
        condition.Col.StartsWith("vs.", StringComparison.Ordinal) ? new Condition(true, condition with { Col = condition.Col[3..] }) : new Condition(false, condition);

    private static bool IsParseColumn(string column) => ParseColumns.Contains(column);

    private static CommandOutcome<FormsQueryResponse> Evaluate(QueryRecord query, ReadSide at, ReadSide? vs, List<Condition> conditions, SortSpec sort)
    {
        var plain = query with { At = null, Vs = null, Sort = null, Where = [] };
        var atConditions = conditions.Where(condition => !condition.Vs).Select(condition => condition.Inner).ToList();
        var vsConditions = conditions.Where(condition => condition.Vs).Select(condition => condition.Inner).ToList();
        var atResult = Select(plain, at, atConditions);
        HashSet<string>? atMatched = vs is null || atConditions.Count > 0 ? [.. atResult.Rows.Select(row => row.Id)] : null;
        HashSet<string>? vsMatched = vs is null || vsConditions.Count == 0 ? null : [.. Select(plain, vs, vsConditions).Rows.Select(row => row.Id)];
        var result = vs is null ? (query.Group.Count > 0 ? atResult : atResult with { Groups = [], Ids = [] }) : new QueryResult([], [], []);
        var atRows = at.Rows.ToDictionary(row => row.Form.Id, StringComparer.Ordinal);
        var vsRows = vs?.Rows.ToDictionary(row => row.Form.Id, StringComparer.Ordinal) ?? [];
        var ids = atRows.Keys.Union(vsRows.Keys, StringComparer.Ordinal)
            .Where(id => (atMatched is null || atMatched.Contains(id)) && (vsMatched is null || vsMatched.Contains(id)));
        var paired = vs is null && query.Group.Count > 0 ? []
            : sort.Apply([.. ids.Select(id => new QueryPairedRow(id, atRows.GetValueOrDefault(id), vsRows.GetValueOrDefault(id)))]);
        var states = vs is null ? new[] { at.State } : [at.State, vs.State];
        var trialId = states.Select(state => state.TrialId).FirstOrDefault(id => id is not null) ?? "";
        var notMeasured = new[] { at, vs }.OfType<ReadSide>()
            .Where(side => !string.IsNullOrWhiteSpace(side.UnreadNote))
            .Select(side => $"{side.State.Side}: {side.UnreadNote}")
            .ToArray();
        var response = new FormsQueryResponse(trialId, "", "", false, 0, result)
        {
            Sides = new QuerySidesResult(QuerySidesResult.CurrentVersion, vs is null ? QuerySideNames.At : QuerySideNames.Vs, states, paired),
            NotMeasured = notMeasured,
        };
        return CommandOutcome<FormsQueryResponse>.Success(response);
    }

    private static QueryResult Select(QueryRecord template, ReadSide side, IReadOnlyList<QueryCondition> conditions)
    {
        var parseConditions = conditions.Where(condition => IsParseColumn(condition.Col)).ToList();
        var formConditions = conditions.Where(condition => !IsParseColumn(condition.Col)).ToList();
        var rows = side.Rows.Where(row => parseConditions.All(condition => ParseMatches(row, condition)))
            .Select(row => row.Form).ToList();
        return FormQuery.Run(template with { Where = formConditions }, rows, side.Graphemes, classes: side.Classes);
    }

    private static bool ParseMatches(QuerySideRow row, QueryCondition condition)
    {
        if (condition.Col == QuerySideNames.ParseTokens || CorpusFormsQuery.IsNumeric(condition.Col))
        {
            if (!long.TryParse(condition.Value, out var number)) throw new ArgumentException($"{condition.Col} compares with a whole number.");
            long have = condition.Col == CorpusFormsQuery.ReadingsColumn ? row.Parse.Readings.Count : row.Form.Tokens ?? 0;
            return condition.Op switch
            {
                "is" => have == number, "not" => have != number, "<" => have < number, ">" => have > number,
                _ => throw new ArgumentException($"{condition.Col} takes =, not, < or >."),
            };
        }
        var text = condition.Col == CorpusFormsQuery.SignatureColumn
            ? BaselineSet.SignatureText(new WordReadings(row.Parse.State, row.Parse.Readings))
            : row.Parse.State;
        var values = condition.Value.Split(',', StringSplitOptions.TrimEntries);
        return condition.Op switch
        {
            "is" => text == condition.Value,
            "in" => values.Contains(text),
            "not" => text != condition.Value,
            _ => throw new ArgumentException($"{condition.Col} takes =, in or not."),
        };
    }

    private sealed record SortSpec(bool Vs, string Column, bool Descending)
    {
        public IReadOnlyList<QueryPairedRow> Apply(List<QueryPairedRow> rows)
        {
            string Key(QueryPairedRow row) => Value(Pick(row), Column);
            QuerySideRow? Pick(QueryPairedRow row) => Vs ? row.Vs : row.At;
            var numeric = Column == QuerySideNames.ParseTokens || CorpusFormsQuery.IsNumeric(Column);
            var present = rows.Where(row => Pick(row) is not null).ToList();
            var absent = rows.Where(row => Pick(row) is null).OrderBy(row => row.Id, StringComparer.Ordinal);
            IOrderedEnumerable<QueryPairedRow> ordered = numeric
                ? (Descending ? present.OrderByDescending(row => long.Parse(Key(row))) : present.OrderBy(row => long.Parse(Key(row))))
                : (Descending ? present.OrderByDescending(Key, StringComparer.Ordinal) : present.OrderBy(Key, StringComparer.Ordinal));
            return [.. ordered.ThenBy(row => row.Id, StringComparer.Ordinal), .. absent];
        }
    }

    private static string Value(QuerySideRow? row, string column) => row is null ? "" : column switch
    {
        "form" => row.Form.Form, "base" => row.Form.Base, "kind" => row.Form.Kind, "entry" => row.Form.Entry, "id" => row.Form.Id,
        "morph-type" => row.Form.MorphType, "variant-type" => row.Form.VariantType,
        "environments" => string.Join(",", row.Form.Environments), "category" => string.Join(",", row.Form.Category),
        "tokens" => (row.Form.Tokens ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
        CorpusFormsQuery.ParseStateColumn => row.Parse.State,
        QuerySideNames.ParseTokens => (row.Form.Tokens ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
        CorpusFormsQuery.ReadingsColumn => row.Parse.Readings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        CorpusFormsQuery.SignatureColumn => BaselineSet.SignatureText(new WordReadings(row.Parse.State, row.Parse.Readings)),
        _ => "",
    };

    private static SortSpec ParseSort(string? text, bool both, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return new SortSpec(false, "form", false);
        var descending = false;
        var body = text.Trim();
        if (body.EndsWith(":desc", StringComparison.Ordinal)) { descending = true; body = body[..^5]; }
        else if (body.EndsWith(":asc", StringComparison.Ordinal)) body = body[..^4];
        var split = Split(new QueryCondition(body, "is", ""));
        if (!SortColumns.Contains(split.Inner.Col))
        {
            error = $"--sort names one of {string.Join(", ", SortColumns)}, optionally prefixed vs. and suffixed :desc.";
            return new SortSpec(false, "form", false);
        }
        if (split.Vs && !both) error = $"--sort {text.Trim()} reads the --vs side; give --vs.";
        return new SortSpec(split.Vs, split.Inner.Col, descending);
    }

    private static readonly Dictionary<string, string> NextFacts = new(StringComparer.Ordinal) { ["next"] = FormsNext };

    private static CommandOutcome<FormsQueryResponse> Refuse(string code, FailureReason reason, string message,
        IReadOnlyDictionary<string, string>? facts = null) =>
        CommandOutcome<FormsQueryResponse>.Refused(new Refusal(code, reason, message, facts));
}
