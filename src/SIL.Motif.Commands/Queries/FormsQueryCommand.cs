using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Phon;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>One request for read-only Trial facts.</summary>
/// <param name="FwDataPath">The project.</param>
/// <param name="ProductVersion">The product version the answer is stamped with.</param>
/// <param name="Query">The query.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">A file to write every row to; the page carries its receipt.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor; the page is cut to fit the budget with that command in it.</param>
public sealed record FormsQueryRequest(string FwDataPath, string ProductVersion, QueryRecord Query,
    string? Cursor = null, string? Out = null, bool Force = false, [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);

/// <summary>A query result and the identity and freshness of its source.</summary>
public sealed record FormsQueryResponse(string TrialId, string GrammarHash, string BundleId, bool IsStale,
    int UnresolvedVariants, QueryResult Result)
{
    /// <summary>The version of the query language and answer shape this response follows.</summary>
    public string SchemaVersion { get; init; } = QueryDocument.Version;

    /// <summary>What the facts did not measure that this query's source would otherwise present as complete.</summary>
    public IReadOnlyList<string> NotMeasured { get; init; } = [];

    /// <summary>The source this answer was read from when it is not the Trial's forms, for a reader that renders by source; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    /// <summary>The sides of a query run with <c>--at</c>, with each row's parse state and analyses; null for a run on the latest Trial.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QuerySidesResult? Sides { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding the whole answer, when an <c>out</c> file was asked for.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>How many rows, groups, ids or items the answer holds before any page cuts it.</summary>
    internal int RowCount => new[] { Result.Rows.Count, Result.Groups.Count, Result.Ids.Count, Result.Items?.Count ?? 0, Sides?.Rows.Count ?? 0 }.Max();

    /// <summary>The cursor that starts the next page; null on the last page.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? NextCursor => Result.Truncated?.NextCursor;

    /// <summary>This page with the command for the next one, built from its cursor; unchanged on the last page.</summary>
    public FormsQueryResponse WithNextStep(Func<string, string> step) =>
        NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>
    /// The rows, groups, ids or items from <paramref name="offset"/> on, at most <paramref name="rows"/> of them; the sides rows of
    /// an <c>--at</c> run are cut the same way. What follows is counted in <c>truncated</c> and read with its cursor.
    /// </summary>
    internal FormsQueryResponse Window(int offset, int rows)
    {
        var result = Result;
        var total = RowCount;
        var shown = Math.Max(0, Math.Min(rows, total - offset));
        var left = total - offset - shown;
        IReadOnlyList<T> Cut<T>(IReadOnlyList<T> all) => [.. all.Skip(offset).Take(rows)];
        var cut = result with
        {
            Rows = Cut(result.Rows), Groups = Cut(result.Groups), Ids = Cut(result.Ids),
            Items = result.Items is null ? null : Cut(result.Items),
            Truncated = left > 0 ? new RowsTruncated(left, shown, total, ResultPaging.Cursor(offset + shown)) : null,
        };
        return this with { Result = cut, Sides = Sides is null ? null : Sides with { Rows = Cut(Sides.Rows) } };
    }
}

/// <summary>Runs a query over the forms, stems, uses or objects source of the last completed Trial's materialized facts.</summary>
public static class FormsQueryCommand
{
    /// <summary>Reads the current Trial and evaluates a closed query record.</summary>
    public static CommandOutcome<FormsQueryResponse> Run(FormsQueryRequest request, Actor actor, FormsQuerySnapshotCache? cache = null,
        string? parserPath = null) => RunBuilt(request, actor, cache, parserPath, null, null);

    // A test passes the builder that replays recorded parses and a cache folder of its own.
    internal static CommandOutcome<FormsQueryResponse> RunBuilt(FormsQueryRequest request, Actor actor, FormsQuerySnapshotCache? cache,
        string? parserPath, IRealizesIndexBuilder? indexBuilder, string? cacheRoot)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.CheckQueryState(request.Query.At, request.FwDataPath, actor, argument: "at") is { } atRefused)
            return CommandOutcome<FormsQueryResponse>.Refused(atRefused);
        if (ReadFileGuard.CheckQueryState(request.Query.Vs, request.FwDataPath, actor, argument: "vs") is { } vsRefused)
            return CommandOutcome<FormsQueryResponse>.Refused(vsRefused);
        var outcome = RunUnlimited(request, cache, parserPath, indexBuilder, cacheRoot);
        return outcome.Succeeded ? Page(outcome.Value!, request, actor) : outcome;
    }

    // An explicit limit keeps that many rows, else a page fits the read budget; --out holds the same page.
    private static CommandOutcome<FormsQueryResponse> Page(FormsQueryResponse whole, FormsQueryRequest request, Actor actor)
    {
        if (ReadPaging.Offset(request.Cursor, out var offset) is { } invalidCursor)
            return CommandOutcome<FormsQueryResponse>.Refused(invalidCursor);
        if (request.Out is { } path)
        {
            var written = OutFileGuard.WriteJson(path, request.Force,
                request.Query.Limit is null && offset == 0 ? whole : whole.Window(offset, request.Query.Limit ?? int.MaxValue),
                ReadFile.RowsWritten(whole.RowCount, offset, request.Query.Limit), request.FwDataPath, actor);
            if (written.Refusal is not null) return CommandOutcome<FormsQueryResponse>.Refused(written.Refusal);
            whole = whole with { Out = written.Receipt };
        }
        FormsQueryResponse Step(FormsQueryResponse page) => request.NextStep is { } step ? page.WithNextStep(step) : page;
        return CommandOutcome<FormsQueryResponse>.Success(Step(request.Query.Limit is { } limit
            ? whole.Window(offset, limit)
            : ReadBudget.Fit(ResultPaging.MaxLimit, rows => whole.Window(offset, rows), Step)));
    }

    /// <summary>Whether every state the query names (<c>--at</c> and <c>--vs</c>) is a <c>file:</c> state, which is read in place without the project or its store.</summary>
    public static bool ReadsFilesOnly(QueryRecord query) =>
        QueryState.FilePathOf(query.At) is not null && (query.Vs is null || QueryState.FilePathOf(query.Vs) is not null);

    // Any --at state reads sides; --vs and --sort name a state to read too.
    private static string NoTrialRowsMessage(string fwDataPath) =>
        "Query rows are built by a Trial. Run: " + TrialAdvice.Command(fwDataPath, "<proposalId>") +
        ", then query again; or read the forms of the Baseline with --at baseline.";

    private static bool ReadsSides(QueryRecord query) => query.At is not null || query.Vs is not null || query.Sort is not null;

    private static CommandOutcome<FormsQueryResponse> RunUnlimited(FormsQueryRequest request, FormsQuerySnapshotCache? cache,
        string? parserPath, IRealizesIndexBuilder? indexBuilder, string? cacheRoot) =>
        request.Query.From == QuerySources.Wordforms ? WordformsQuery.Run(request) :
        ReadsSides(request.Query)
            ? FormsQuerySides.RunAt(request, parserPath, indexBuilder, cacheRoot)
            : ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryNoTrialRows, FailureReason.NotFound, NoTrialRowsMessage(request.FwDataPath))),
            (database, project) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction(deferred: true);
            var identity = QuerySnapshotStore.ReadIdentity(connection, transaction);
            if (identity is null)
            {
                cache?.Clear();
                return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryNoTrialRows, FailureReason.NotFound,
                    NoTrialRowsMessage(request.FwDataPath)));
            }
            var formEntries = request.Query.Change is null ? null
                : (IReadOnlyCollection<(string Form, string Entry)>?)QuerySnapshotStore.ReadFormEntries(connection, transaction);
            CommandOutcome<FormsQueryResponse> Evaluate(QuerySnapshotStore.Stored snapshot)
            {
                try
                {
                    var query = request.Query.Fold?.Split(',', StringSplitOptions.TrimEntries).Contains(QueryFold.ProjectToken) == true
                        ? request.Query with { Fold = QueryFold.ResolveProject(request.Query.Fold, ProjectFold(project)) }
                        : request.Query;
                    var coverage = snapshot.Snapshot.Coverage ?? QueryCoverage.Complete;
                    if (NotMeasuredRefusal(query, coverage) is { } notMeasured)
                        return CommandOutcome<FormsQueryResponse>.Refused(notMeasured);
                    QueryResult result;
                    IReadOnlyList<string> hypothesisNotes = [];
                    var classes = NeedsSegmentClasses(query) ? ReadSegmentClasses(database, project) : null;
                    if (query.From == QuerySources.Forms)
                    {
                        if ((query.Where?.Any(condition => condition?.Col == "tokens") == true ||
                             QueryExprTools.Leaves(query.Filter).Any(leaf => leaf.Field == "tokens") ||
                             query.Group?.Contains("tokens") == true) &&
                            snapshot.Snapshot.Forms.All(form => form.Tokens is null))
                            return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryInvalid,
                                FailureReason.InvalidArgument, "Token frequency is not available in this evidence."));
                        PhonSession? phon = null;
                        if (QueryExprTools.HasPatterns(query.Filter))
                        {
                            var matcher = PhonMatchers.ForProject(database, project, request.FwDataPath, parserPath);
                            if (!matcher.Succeeded) return CommandOutcome<FormsQueryResponse>.Refused(matcher.Refusal!);
                            phon = new PhonSession(matcher.Value!, segmentTest: PhonSegmentTest.Normalize(query.SegmentTest));
                        }
                        result = FormQuery.Run(query, snapshot.Snapshot.Forms, snapshot.Snapshot.Graphemes, phon, classes);
                    }
                    else if (query.Change is not null)
                    {
                        if (query.From != QuerySources.Stems)
                            return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryInvalid,
                                FailureReason.InvalidArgument, "A hypothesised change applies to the stems source."));
                        var inputs = QueryHypothesisInputsReader.Read(query, project, database, formEntries, classes);
                        result = FormQuery.RunHypothesis(query, snapshot.Snapshot.Stems ?? [], snapshot.Snapshot.Graphemes, inputs);
                        hypothesisNotes = result.Notes ?? [];
                    }
                    else
                    {
                        var rows = query.From switch
                        {
                            QuerySources.Stems => snapshot.Snapshot.Stems,
                            QuerySources.Uses => snapshot.Snapshot.Uses,
                            QuerySources.Objects => snapshot.Snapshot.Objects,
                            _ => throw new ArgumentException($"Unknown query source '{query.From}'."),
                        };
                        result = FormQuery.RunRows(query, rows ?? [], snapshot.Snapshot.Graphemes, classes);
                    }
                    if (result.Evidence?.SameShape is { } shape)
                    {
                        var ledger = HypothesisCommands.NeighboursOf(new HypothesisRepository(database), $"change={shape.Change}",
                            shape.Change, "", "", "");
                        result = result with { Evidence = result.Evidence with { SameShape = shape with { Ledger = ledger } } };
                    }
                    var trial = new JobRepository(database).Get(snapshot.TrialId);
                    var stale = trial is null || trial.ProjectKey != ProjectWorkspaceKey.Compute(project) ||
                        trial.Kind != TrialJobHandler.TrialKind ||
                        new TrialReviewCommands(database, parserPath).EvidenceFreshness(trial, Trials.ProposalOf(trial))
                            .Relation != FreshnessRelation.Current ||
                        (File.Exists(project.FullFwDataPath) &&
                         File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks > snapshot.SourceWriteTicks);
                    return CommandOutcome<FormsQueryResponse>.Success(new(snapshot.TrialId, snapshot.GrammarHash,
                        snapshot.BundleId, stale, snapshot.Snapshot.UnresolvedVariants, result) { NotMeasured = [.. NotMeasuredNotes(query.From, coverage), .. hypothesisNotes] });
                }
                catch (QueryRefusalException error)
                {
                    return CommandOutcome<FormsQueryResponse>.Refused(error.Refusal);
                }
                catch (QueryTooManyGroupsException error)
                {
                    return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryTooManyGroups,
                        FailureReason.InvalidArgument, error.Message));
                }
                catch (QueryMixedUnitsException error)
                {
                    return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryMixedUnits,
                        FailureReason.InvalidArgument, error.Message));
                }
                catch (QueryNotMeasuredException error)
                {
                    return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryNotMeasured,
                        FailureReason.InvalidArgument, error.Message));
                }
                catch (ArgumentException error)
                {
                    return CommandOutcome<FormsQueryResponse>.Refused(new Refusal(RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
                        error.Message));
                }
            }
            if (cache is not null)
                return cache.Use(project.FullFwDataPath, identity.Value.TrialId + "\0" + identity.Value.BundleId,
                    () => QuerySnapshotStore.Read(connection, transaction)!, Evaluate);
            return Evaluate(QuerySnapshotStore.Read(connection, transaction, [request.Query.From], UseTargetKinds(request.Query))!);
        });

    private static readonly string[] AllKinds = ["environment", "natural-class", "exception-feature", "category", "slot", "inflection-class"];

    // Values the is, in and not selectors of a column leave selectable.
    private static HashSet<string> Selected(QueryRecord query, string column)
    {
        var selected = new HashSet<string>(AllKinds, StringComparer.Ordinal);
        // A predicate under or or not narrows nothing safely, so the column stays fully selectable.
        if (QueryExprTools.Required(query.Filter).Count(leaf => leaf.Field == column) !=
            QueryExprTools.Leaves(query.Filter).Count(leaf => leaf.Field == column))
            return selected;
        foreach (var condition in (query.Where ?? []).Concat(QueryExprTools.Required(query.Filter)
                     .Select(QueryExprTools.ToCondition).OfType<QueryCondition>()))
        {
            if (condition?.Col != column || condition.Value is null) continue;
            var values = condition.Value.Split(',', StringSplitOptions.TrimEntries);
            if (condition.Op == "is") selected.IntersectWith([condition.Value]);
            else if (condition.Op == "in") selected.IntersectWith(values);
            else if (condition.Op == "not") selected.Remove(condition.Value);
        }
        return selected;
    }

    private static Refusal? NotMeasuredRefusal(QueryRecord query, QueryCoverage coverage)
    {
        if (query.From == QuerySources.Uses && coverage.MissingUseKinds.Count > 0 &&
            ((query.Where ?? []).Any(c => c?.Col == "target-kind" && c.Op is "is" or "in" or "not") ||
             QueryExprTools.Leaves(query.Filter).Any(leaf => leaf.Field == "target-kind")))
        {
            var missing = Selected(query, "target-kind").Intersect(coverage.MissingUseKinds).Order(StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
                return new Refusal(RefusalCodes.QueryNotMeasured, FailureReason.InvalidArgument,
                    $"These facts did not measure uses of target kind {string.Join(", ", missing)}; a result would read as none. " +
                    "Run a Trial on full facts, or select only environment or natural-class targets.");
        }
        if (query.From == QuerySources.Objects && coverage.MissingObjectClasses.Count > 0 &&
            ((query.Where ?? []).Any(c => c?.Col is "uses" or "applied") || (query.Group ?? []).Any(g => g is "uses" or "applied") ||
             QueryExprTools.Leaves(query.Filter).Any(leaf => leaf.Field is "uses" or "applied") ||
             query.Distinct is "uses" or "applied"))
        {
            var missing = Selected(query, "class").Intersect(coverage.MissingObjectClasses).Order(StringComparer.Ordinal).ToArray();
            if (missing.Length > 0)
                return new Refusal(RefusalCodes.QueryNotMeasured, FailureReason.InvalidArgument,
                    $"These facts did not measure uses or applied of {string.Join(", ", missing)} objects; a result would read as zero. " +
                    "Select class environment or natural-class, or run a Trial on full facts.");
        }
        return null;
    }

    private static string[] NotMeasuredNotes(string source, QueryCoverage coverage) => source switch
    {
        QuerySources.Uses when coverage.MissingUseKinds.Count > 0 =>
            [$"Not measured: no uses rows for target kinds {string.Join(", ", coverage.MissingUseKinds)}."],
        QuerySources.Objects when coverage.MissingObjectClasses.Count > 0 =>
            [$"Not measured: uses and applied of {string.Join(", ", coverage.MissingObjectClasses)} objects (shown empty, not zero)."],
        QuerySources.Stems when coverage.Light => ["Not measured: a gloss that exists only as a definition reads none."],
        _ => [],
    };

    // A target-kind selector narrows the uses rows decoded; the query still applies every selector itself.
    private static string[]? UseTargetKinds(QueryRecord query) => query.From != QuerySources.Uses ? null :
        (query.Where?.FirstOrDefault(c => c?.Col == "target-kind" && c.Op is "is" or "in" && c.Value is not null)
            ?? QueryExprTools.Required(query.Filter).Select(QueryExprTools.ToCondition).OfType<QueryCondition>()
                .FirstOrDefault(c => c.Col == "target-kind" && c.Op is "is" or "in"))
            ?.Value.Split(',', StringSplitOptions.TrimEntries);

    internal static bool NeedsSegmentClasses(QueryRecord query) =>
        query.Change is not null ||
        query.Evidence ||
        query.Score?.Count > 0 ||
        query.Exceptions?.Count > 0 ||
        query.Context?.Count > 0 ||
        (query.From is QuerySources.Forms or QuerySources.Stems &&
         ((query.Where ?? []).Any(c => c?.Col is "shape" or "syllables") ||
          (query.Group ?? []).Any(g => g is "shape" or "syllables") ||
          QueryExprTools.Leaves(query.Filter).Any(leaf => leaf.Field is "shape" or "syllables") ||
          query.Distinct is "shape" or "syllables"));

    private static SegmentClasses ReadSegmentClasses(MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project)
    {
        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
        if (baseline is null || !File.Exists(baseline.FwDataPath)) return SegmentClasses.Empty;
        using var reader = BaselineReadScope.Open(baseline.FwDataPath);
        return FormSegmentation.Classes(reader.Cache);
    }

    internal static IReadOnlyList<FoldRule> ProjectFold(SIL.Motif.Contract.Projects.ProjectLocator project)
    {
        try
        {
            return [.. new ProjectConfigurationReader().Read(project).ParsimonyFold
                .Select(text => FoldRule.TryParse(text, out var rule) ? rule : null).OfType<FoldRule>()];
        }
        catch (ProjectConfigurationException)
        {
            return [];
        }
    }
}

/// <summary>Keeps at most one decoded Trial while serializing readers that use it.</summary>
public sealed class FormsQuerySnapshotCache
{
    private readonly object _gate = new();
    private string? _project;
    private string? _trial;
    private QuerySnapshotStore.Stored? _snapshot;

    internal void Clear()
    {
        lock (_gate) { _snapshot = null; _project = null; _trial = null; }
    }

    internal T Use<T>(string project, string trial, Func<QuerySnapshotStore.Stored> load,
        Func<QuerySnapshotStore.Stored, T> use)
    {
        lock (_gate)
        {
            if (_snapshot is null || _project != project || _trial != trial)
            {
                _snapshot = null;
                _project = null;
                _trial = null;
                _snapshot = load();
                _project = project;
                _trial = trial;
            }
            return use(_snapshot);
        }
    }
}
