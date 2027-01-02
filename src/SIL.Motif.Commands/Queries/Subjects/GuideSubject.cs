using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The <c>guide</c> subject and the <c>guide</c> column of the others: both directions of the Guide's links, from one scan of the project's Guide.</summary>
internal static class GuideSubject
{
    /// <summary>The name of the column that joins a row to the sections that cite it.</summary>
    internal const string Column = "guide";

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LcmCache, GuideLinkIndex> Indexes = new();

    /// <summary>The Guide index of <paramref name="cache"/>, scanned once per open project copy.</summary>
    internal static GuideLinkIndex IndexOf(LcmCache cache) => Indexes.GetValue(cache, GuideLinkIndex.Build);

    /// <summary>One section as a <c>guide</c> column cell: its id and number are what a filter matches.</summary>
    internal static JsonObject Cell(GuideSection section) => new()
    {
        ["id"] = section.CanonicalIdText, ["name"] = section.Number.Length > 0 ? section.Number : section.Title, ["title"] = section.Title,
    };

    /// <summary>The texts a filter reads in a guide cell: each section's canonical id and its number.</summary>
    internal static IReadOnlyList<string> Flat(IEnumerable<GuideSection> sections) =>
        [.. sections.SelectMany(section => section.Number.Length > 0 ? new[] { section.CanonicalIdText, section.Number } : [section.CanonicalIdText])];

    /// <summary>The rows with a <c>guide</c> value: every object's own sections, and those of the owners that hold it.</summary>
    internal static IEnumerable<SubjectRow> WithColumn(LcmCache cache, IEnumerable<SubjectRow> rows, GuideLinkIndex index)
    {
        foreach (var row in rows)
        {
            var sections = CanonicalId.TryParse(row.Id.Split('>')[0], out var id) ? index.SectionsFor(cache, id.ToGuid()) : [];
            var values = new Dictionary<string, JsonNode?>(row.Values, StringComparer.Ordinal)
                { [Column] = new JsonArray([.. sections.Select(section => (JsonNode)Cell(section))]) };
            var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [Column] = Flat(sections) };
            foreach (var (name, _) in row.Values) flats[name] = row.Flat(name);
            yield return new SubjectRow(row.Id, values, flats);
        }
    }

    /// <summary>One row per Guide section; <paramref name="queried"/> are the ids a <c>cites</c> filter names, matched through their owners.</summary>
    internal static IEnumerable<SubjectRow> Rows(LcmCache cache, GuideLinkIndex index, IReadOnlySet<string> needed, IReadOnlyList<string> queried,
        IReadOnlyList<string> patternIds, IReadOnlyDictionary<string, GuideSectionHit>? affected = null)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var chains = new List<(string Id, HashSet<Guid> Chain)>();
        foreach (var text in queried)
        {
            if (!CanonicalId.TryParse(text, out var parsed)) continue;
            var chain = new HashSet<Guid> { parsed.ToGuid() };
            if (repository.TryGetObject(parsed.ToGuid(), out var item))
                for (var at = item.Owner; at is not null; at = at.Owner)
                {
                    chain.Add(at.Guid);
                    if (at is ICmPossibilityList or ILangProject) break;
                }
            chains.Add((CanonicalId.FromGuid(parsed.ToGuid()).Value, chain));
        }
        foreach (var section in index.Sections)
        {
            GuideSectionHit? hit = null;
            if (affected is not null && !affected.TryGetValue(section.CanonicalIdText, out hit)) continue;
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["id"] = section.CanonicalIdText };
            if (hit is not null && needed.Contains("reason")) values["reason"] = hit.Reason;
            if (hit is not null && needed.Contains("via")) values["via"] = new JsonArray([.. hit.Via.Select(item => (JsonNode)item)]);
            var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (needed.Contains("number")) values["number"] = section.Number;
            if (needed.Contains("title")) values["title"] = section.Title;
            if (needed.Contains("parent")) values["parent"] = section.Parent is { } parent ? CanonicalId.FromGuid(parent).Value : null;
            if (needed.Contains("links")) values["links"] = section.Links.Count;
            if (needed.Contains("words")) values["words"] = section.Words.Count;
            if (needed.Contains("cites"))
            {
                var direct = section.Links.Select(link => CanonicalId.FromGuid(link).Value).ToList();
                values["cites"] = new JsonArray([.. direct.Select(item => (JsonNode)item)]);
                flats["cites"] = [.. direct.Concat(chains.Where(chain => section.Links.Any(chain.Chain.Contains)).Select(chain => chain.Id)).Distinct(StringComparer.Ordinal)];
            }
            if (needed.Contains("word"))
                values["word"] = new JsonArray([.. section.Words.Select(word => (JsonNode)word.Form)]);
            if (needed.Contains("pattern-count")) values["pattern-count"] = section.Patterns.Count;
            if (needed.Contains("pattern"))
                values["pattern"] = new JsonArray([.. section.Patterns.Select(pattern => (JsonNode)CanonicalId.FromGuid(pattern.Id).Value)]);
            if (needed.Contains("pattern-state"))
                values["pattern-state"] = new JsonArray([.. section.Patterns.Select(pattern => (JsonNode)pattern.State)]);
            if (needed.Contains("patterns"))
                values["patterns"] = PatternPage(section, patternIds);
            if (needed.Contains("cited"))
                values["cited"] = new JsonArray([.. section.Links.Select(link => (JsonNode)Cited(repository, link))]);
            yield return new SubjectRow(section.CanonicalIdText, values, flats);
        }
        foreach (var hit in affected?.Values.Where(hit => hit.Created) ?? [])
        {
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["id"] = hit.Id };
            if (needed.Contains("reason")) values["reason"] = hit.Reason;
            if (needed.Contains("via")) values["via"] = new JsonArray([.. hit.Via.Select(item => (JsonNode)item)]);
            if (needed.Contains("number")) values["number"] = hit.Number;
            if (needed.Contains("title")) values["title"] = hit.Title;
            if (needed.Contains("parent")) values["parent"] = null;
            if (needed.Contains("links")) values["links"] = 0;
            if (needed.Contains("words")) values["words"] = 0;
            if (needed.Contains("cites")) values["cites"] = new JsonArray();
            if (needed.Contains("word")) values["word"] = new JsonArray();
            if (needed.Contains("cited")) values["cited"] = new JsonArray();
            yield return new SubjectRow(hit.Id, values, new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// The ambiguity patterns of the whole Guide by state, as {total, ok, dangling, retired, unreadable} and {counting}: the patterns that cover words now
    /// (<c>GuidePatternRules.Counts</c>). It is the answer's header, so a lane sees how much coverage the Guide holds before it reads rows.
    /// </summary>
    internal static JsonObject PatternCounts(GuideLinkIndex index)
    {
        var all = index.Sections.SelectMany(section => section.Patterns).ToList();
        var counts = new JsonObject { ["total"] = all.Count, ["counting"] = all.Count(GuidePatternRules.Counts) };
        foreach (var state in new[] { GdrPattern.Ok, GdrPattern.DanglingState, GdrPattern.Retired, GdrPattern.Unreadable })
            counts[state] = all.Count(pattern => pattern.State == state);
        return counts;
    }

    // The bytes of patterns one row shows before it points at the rest, so the row stays inside the read budget.
    private const int PatternBytes = 5000;

    // A section's pattern cells, or those a filter names; past the byte share the list ends with {omitted, next}.
    private static JsonArray PatternPage(GuideSection section, IReadOnlyList<string> patternIds)
    {
        var wanted = section.Patterns.Where(pattern => patternIds.Count == 0 || patternIds.Contains(CanonicalId.FromGuid(pattern.Id).Value, StringComparer.Ordinal)).ToList();
        var page = new JsonArray();
        var bytes = 0;
        var shown = 0;
        foreach (var pattern in wanted)
        {
            var cell = PatternCell(pattern);
            var size = System.Text.Encoding.UTF8.GetByteCount(cell.ToJsonString());
            if (shown > 0 && bytes + size > PatternBytes) break;
            page.Add(cell);
            bytes += size;
            shown++;
        }
        if (shown < wanted.Count)
        {
            var rest = wanted.Skip(shown).Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).ToList();
            page.Add(new JsonObject
            {
                ["omitted"] = rest.Count,
                ["next"] = $"motif query guide --project <fwdata> --where 'id is {section.CanonicalIdText} and pattern has {string.Join(",", rest)}' --select id,+patterns",
            });
        }
        return page;
    }

    private static JsonObject PatternCell(GdrPattern pattern)
    {
        static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
        static JsonNode? Link(Guid? guid) => guid is { } value ? Id(value) : null;
        return new JsonObject
        {
            ["id"] = Id(pattern.Id), ["name"] = pattern.Name,
            ["by"] = pattern.Block?.By, ["class"] = pattern.Block?.Class, ["at"] = pattern.Block?.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["pos"] = Link(pattern.Block?.Pos), ["inflclass"] = Link(pattern.Block?.InflClass), ["slot"] = Link(pattern.Block?.Slot),
            ["stamp"] = pattern.Block?.Stamp, ["morphemes"] = pattern.Block?.Morphemes,
            ["retired"] = pattern.Block?.Retirement is { } retirement ? retirement.By + " " + retirement.At.UtcDateTime.ToString(GuidePatternBlock.TimeFormat, System.Globalization.CultureInfo.InvariantCulture) : null,
            ["approved"] = pattern.Block?.Approval is { } approval ? approval.By + " " + approval.At.UtcDateTime.ToString(GuidePatternBlock.TimeFormat, System.Globalization.CultureInfo.InvariantCulture) : null,
            ["tier"] = pattern.Block is null ? null : pattern.Block.Approval is not null ? "approved" : pattern.Block.Class,
            ["reaffirmed"] = new JsonArray([.. (pattern.Block?.Reaffirmed ?? []).Select(item => (JsonNode)(item.Line()[(GuidePatternBlock.ReaffirmedKey.Length + 2)..]))]),
            ["state"] = pattern.State,
            ["problems"] = new JsonArray([.. pattern.Problems.Select(problem => (JsonNode)problem)]),
            ["forms"] = new JsonArray([.. pattern.Forms.Select(form => (JsonNode)new JsonObject
            {
                ["id"] = Id(form.Id), ["name"] = form.Name,
                ["morphemes"] = new JsonArray([.. form.Morphemes.Select(morpheme => (JsonNode)Id(morpheme))]),
                ["problem"] = form.Problem,
            })]),
        };
    }

    private static JsonObject Cited(ICmObjectRepository repository, Guid link)
    {
        var id = CanonicalId.FromGuid(link).Value;
        if (!repository.TryGetObject(link, out var item)) return new JsonObject { ["id"] = id, ["class"] = "missing", ["label"] = null };
        string? label;
        try { label = item.ShortName; }
        catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) { label = null; }
        return new JsonObject { ["id"] = id, ["class"] = item.ClassName, ["label"] = label };
    }

    /// <summary>
    /// The ids a filter names in <paramref name="column"/> with <c>=</c>, <c>in</c> or <c>has</c>, in the order written; empty when there is
    /// no <c>--where</c> or it does not parse (the plan has already refused that).
    /// </summary>
    internal static IReadOnlyList<string> Named(string? where, string column)
    {
        if (string.IsNullOrWhiteSpace(where) || !QueryExprText.TryParse(where, out var expr, out _)) return [];
        var names = new List<string>();
        foreach (var leaf in QueryExprTools.Leaves(expr).Where(leaf => leaf.Field == column &&
                     leaf.Op is QueryOps.Eq or QueryOps.In or QueryOps.Has))
            switch (leaf.Value)
            {
                case string text: names.Add(text); break;
                case string[] many: names.AddRange(many); break;
            }
        return names;
    }

    /// <summary>The not-found refusal for a section id a filter names that the Guide does not hold, or null when every one is there.</summary>
    internal static Refusal? Unknown(GuideLinkIndex index, string? where, string column, IEnumerable<string>? alsoKnown = null)
    {
        foreach (var name in Named(where, column))
            if (index.Find(name).Count == 0 && alsoKnown?.Contains(name, StringComparer.OrdinalIgnoreCase) != true)
                return new Refusal(RefusalCodes.GdrNotFound, FailureReason.NotFound,
                    $"No Grammar Guide section is named '{name}'. List the sections with: motif query guide --project <fwdata>.");
        return null;
    }

    /// <summary>
    /// Reads the Guide as the state <paramref name="at"/> leaves it (#1449) and runs <paramref name="use"/> on its index while the copy is open:
    /// no state or <c>baseline</c> is the current Baseline's copy; a Proposal id is the Proposal's after-grammar (its Trial copy when current, else a
    /// scratch build), so Guide edits the Proposal stages are in it; <c>trial:&lt;jobId&gt;</c> is that Trial's frozen copy; <c>file:</c> is the file.
    /// A <c>draft:</c> or <c>retire:</c> state is estimated from the parse index and holds no Guide, so it is refused as <c>guide.at-baseline-only</c>.
    /// </summary>
    internal static CommandOutcome<T> ReadAt<T>(string project, string? at, string subjectName, Func<GuideLinkIndex, LcmCache, CommandOutcome<T>> use,
        CancellationToken cancellationToken = default) where T : class
    {
        var subject = ReadSubjects.Find(subjectName)!;
        var next = $"motif query {subjectName} --project <fwdata> --at baseline --select form,guide";
        QueryStateKind[] allowed = [QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.Trial, QueryStateKind.File, QueryStateKind.Draft, QueryStateKind.Retire];
        QueryStateKind[] readable = [QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.Trial, QueryStateKind.File];
        if (!QueryState.TryParse("at", string.IsNullOrWhiteSpace(at) ? QueryState.BaselineText : at, allowed, next, out var state, out var refusal) ||
            !QueryState.TryValidateProposalId("at", state, readable, out refusal))
            return CommandOutcome<T>.Refused(refusal!);
        if (state.Kind is QueryStateKind.Draft or QueryStateKind.Retire)
            return CommandOutcome<T>.Refused(AtBaselineOnly(subject, state.ToString(), next));
        if (state.Kind == QueryStateKind.File)
        {
            if (!File.Exists(state.Value))
                return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused, $"{state.Value} is not a file."));
            using var file = BaselineReadCache.Open(state.Value);
            return use(IndexOf(file.Cache), file.Cache);
        }
        return ProjectStoreCommand.ReadExisting(project,
            CommandOutcome<T>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                BaselineAdvice.Missing("There is no Baseline to read the Guide from.", project))),
            (database, located) =>
            {
                if (state.Kind == QueryStateKind.Trial)
                {
                    var copy = TrialScratchPath.ProjectFileForJob(state.Value, ProjectWorkspaceKey.Compute(located));
                    if (copy is null)
                        return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                            $"Trial {state.Value} kept no copy: it was cleared, or never ran. Run the Trial again to bring its Guide back."));
                    using var frozen = BaselineReadCache.Open(copy);
                    return use(IndexOf(frozen.Cache), frozen.Cache);
                }
                if (state.Kind == QueryStateKind.Proposal)
                {
                    var traced = TracedGrammar.Resolve(database, located, state.Value, cancellationToken);
                    if (!traced.Succeeded) return CommandOutcome<T>.Refused(traced.Refusal!);
                    using var after = traced.Value!;
                    using var built = BaselineReadCache.Open(after.FwDataPath);
                    return use(IndexOf(built.Cache), built.Cache);
                }
                var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(located));
                if (baseline is null)
                    return CommandOutcome<T>.Refused(BaselineAdvice.Unavailable(database, located,
                        RefusalCodes.QueryStateUnavailable, "The project has no Baseline yet, or its published copy is missing."));
                using var reader = BaselineReadScope.Open(baseline.FwDataPath);
                return use(IndexOf(reader.Cache), reader.Cache);
            });
    }

    /// <summary>The refusal for the guide column of <paramref name="subject"/> read at a state that is not the current Baseline.</summary>
    internal static Refusal AtBaselineOnly(SubjectDescriptor subject, string state, string next) =>
        new(RefusalCodes.GuideAtBaselineOnly, FailureReason.InvalidArgument,
            $"The guide column of {subject.Name} is read from a grammar copy's Guide, and {state} is estimated from the Baseline's parse index, so it holds no Guide of its own. " +
            "Read --at baseline, a Proposal id or trial:<jobId>, or drop guide.",
            new Dictionary<string, string> { ["subject"] = subject.Name, ["argument"] = "at", ["next"] = next });

    /// <summary>The refusal when the first row of a guide page is alone over the read budget, which the page would otherwise send whole.</summary>
    internal static Refusal? OverBudget(SubjectDescriptor subject, JsonObject page, string? next = null)
    {
        if (subject.Name != ReadSubjects.Guide.Name || page["rows"] is not JsonArray { Count: > 0 } rows || rows[0] is not JsonObject first) return null;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(first.ToJsonString());
        if (bytes <= ReadBudget.Bytes) return null;
        var id = first["id"]?.GetValue<string>() ?? "";
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        return new Refusal(RefusalCodes.GuideRowOverBudget, FailureReason.Refused,
            $"The row of section {id} is {bytes:N0} bytes, over the {ReadBudget.Bytes:N0}-byte read budget. Drop +cited, word or via from --select, " +
            "or write every row to a file with --out <file> (MCP: out).",
            new Dictionary<string, string>
            {
                ["section"] = id, ["bytes"] = bytes.ToString(invariant), ["budgetBytes"] = ReadBudget.Bytes.ToString(invariant),
                ["next"] = next ?? $"motif query guide --project <fwdata> --where 'id is {id}' --select id,number,links,words",
            });
    }

    /// <summary>The columns <c>--affected</c> reads when <c>--select</c> names none.</summary>
    private const string AffectedSelect = "id,number,title,reason,via";

    /// <summary>
    /// <c>query guide --at &lt;proposalId&gt; --affected</c>: the sections the Proposal affects (#1282), from the Guide of the current
    /// Baseline, each with whether the Proposal edits it and the objects it is affected through. A Proposal touching nothing the Guide
    /// cites answers with no rows.
    /// </summary>
    internal static CommandOutcome<JsonObject> RunAffected(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var subject = ReadSubjects.Guide;
        var next = "motif query guide --project <fwdata> --at <proposalId> --affected";
        if (string.IsNullOrWhiteSpace(request.ProjectPath))
            return SubjectEngine.Refuse<JsonObject>(subject, "--affected reads the Proposal of a known project: give --project.", "project", [], next);
        if (string.IsNullOrWhiteSpace(request.At))
            return SubjectEngine.Refuse<JsonObject>(subject, "--affected is the sections of one Proposal: give --at <proposalId>.", "at", [], next);
        if (!QueryState.TryParse("at", request.At, [QueryStateKind.Proposal], next, out var state, out var refusal))
            return CommandOutcome<JsonObject>.Refused(refusal!);
        if (request.Vs is { } vs && !string.Equals(vs.Trim(), QueryState.BaselineText, StringComparison.OrdinalIgnoreCase))
            return SubjectEngine.Refuse<JsonObject>(subject, "--affected joins the Proposal to the Guide of the Baseline: --vs is baseline or omitted.", "vs", [QueryState.BaselineText], next + " --vs baseline");
        query = query with { Select = string.IsNullOrWhiteSpace(query.Select) ? AffectedSelect : query.Select };
        var plan = SubjectEngine.Plan(subject, query);
        if (!plan.Succeeded) return CommandOutcome<JsonObject>.Refused(plan.Refusal!);
        if (plan.Value!.Group.Count > 0 && output is not null)
            return SubjectEngine.Refuse<JsonObject>(subject, "--out writes rows, never groups; drop --group, or read the groups without --out.", "out", [], next + " --out rows.tsv");
        var proposal = state.Value;
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                BaselineAdvice.Missing("There is no Baseline to read.", request.ProjectPath))),
            (database, project) =>
            {
                var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
                try
                {
                    return ProjectReadCache.ReadCurrent(project, baseline, File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks, (cache, _) =>
                    {
                        var operations = SIL.Motif.Commands.Affected.AffectedRunner.OperationsOf(database, proposal, cache);
                        if (!operations.Succeeded) return CommandOutcome<JsonObject>.Refused(operations.Refusal!);
                        var index = IndexOf(cache);
                        var hits = ProposalGuideSections.Compute(index, cache, operations.Value!).ToDictionary(hit => hit.Id, StringComparer.Ordinal);
                        if (Unknown(index, query.Where, "id", hits.Keys) is { } unknown) return CommandOutcome<JsonObject>.Refused(unknown);
                        var result = SubjectEngine.Run(plan.Value, Rows(cache, index, plan.Value.Needed, Named(query.Where, "cites"), Named(query.Where, "pattern"), hits));
                        if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);
                        var header = new JsonObject { ["at"] = proposal, ["vs"] = QueryState.BaselineText, ["affected"] = hits.Count, ["guideState"] = GuideSectionsAffected.BaselineState };
                        if (output is not null) return SubjectRunner.WriteOut(plan.Value, result.Value!, output, actor, header);
                        var page = SubjectEngine.Page(plan.Value, result.Value!, header);
                        return OverBudget(subject, page, next + " --select id,number,reason") is { } over ? CommandOutcome<JsonObject>.Refused(over) : CommandOutcome<JsonObject>.Success(page);
                    });
                }
                catch (Exception ex) when (ProposalGuideSections.IsReadFailure(ex))
                {
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        "The saved project could not be read: " + ProposalGuideSections.Bound(ex.Message)));
                }
            });
    }
}
