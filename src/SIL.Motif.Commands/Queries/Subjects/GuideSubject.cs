using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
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
    private static IReadOnlyList<string> Flat(IEnumerable<GuideSection> sections) =>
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
        IReadOnlyDictionary<string, GuideSectionHit>? affected = null)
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
            if (needed.Contains("cited"))
                values["cited"] = new JsonArray([.. section.Links.Select(link => (JsonNode)Cited(repository, link))]);
            if (needed.Contains("evidence"))
                values["evidence"] = new JsonArray([.. section.Words.Select(word => (JsonNode)new JsonObject
                {
                    ["form"] = word.Form, ["wordId"] = word.WordId is { } wordId ? CanonicalId.FromGuid(wordId).Value : null,
                    ["readings"] = new JsonArray([.. word.Readings.Select(reading => (JsonNode)reading)]),
                })]);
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
            if (needed.Contains("evidence")) values["evidence"] = new JsonArray();
            yield return new SubjectRow(hit.Id, values, new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));
        }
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

    /// <summary>The refusal for the guide column of <paramref name="subject"/> read at a state that is not the current Baseline.</summary>
    internal static Refusal AtBaselineOnly(SubjectDescriptor subject, string state, string next) =>
        new(RefusalCodes.GuideAtBaselineOnly, FailureReason.InvalidArgument,
            $"The guide column of {subject.Name} is read from the current Baseline's Guide, so it cannot answer for {state}, " +
            "which may hold Guide edits the Baseline lacks. Read --at baseline, or drop guide.",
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
            $"The row of section {id} is {bytes:N0} bytes, over the {ReadBudget.Bytes:N0}-byte read budget. Drop +evidence, +cited, word or via from --select, " +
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
    internal static CommandOutcome<JsonObject> RunAffected(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output)
    {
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
                        var operations = AffectedSubject.OperationsOf(database, proposal, cache);
                        if (!operations.Succeeded) return CommandOutcome<JsonObject>.Refused(operations.Refusal!);
                        var index = IndexOf(cache);
                        var hits = ProposalGuideSections.Compute(index, cache, operations.Value!).ToDictionary(hit => hit.Id, StringComparer.Ordinal);
                        if (Unknown(index, query.Where, "id", hits.Keys) is { } unknown) return CommandOutcome<JsonObject>.Refused(unknown);
                        var result = SubjectEngine.Run(plan.Value, Rows(cache, index, plan.Value.Needed, Named(query.Where, "cites"), hits));
                        if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);
                        var header = new JsonObject { ["at"] = proposal, ["vs"] = QueryState.BaselineText, ["affected"] = hits.Count, ["guideState"] = GuideSectionsAffected.BaselineState };
                        if (output is not null) return SubjectRunner.WriteOut(plan.Value, result.Value!, output, header);
                        var page = SubjectEngine.Page(plan.Value, result.Value!, header);
                        return OverBudget(subject, page, next + " --select id,number,reason") is { } over ? CommandOutcome<JsonObject>.Refused(over) : CommandOutcome<JsonObject>.Success(page);
                    });
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                    or UnauthorizedAccessException or ProjectSavingException)
                {
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        "The saved project could not be read: " + ProposalGuideSections.Bound(ex.Message)));
                }
            });
    }
}
