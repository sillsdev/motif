using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Typed sources for the Grammar Guide (#1280). A source is an item of the "Guide Sources" list in FieldWorks, under the item
/// for its kind, with a <see cref="GuideSourceBlock"/> in its Discussion; a section cites it with a linked citation line. Staging
/// writes Proposal operations a person applies. A source is evidence of what a section rests on and approves nothing.
/// </summary>
public static class GuideSourceCommands
{
    /// <summary>The page size when none is given.</summary>
    public const int DefaultLimit = 25;

    /// <summary>The most sources on a page.</summary>
    public const int MaxLimit = 100;

    /// <summary>Stages a source: validates its kind and fields, then writes one Draft operation that also makes the list and the kind item when missing.</summary>
    public static CommandOutcome<GuideSourceAddResponse> Add(GuideSourceAddRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (GuideSourceKind.Find(request.Kind) is not { } kind)
            return Refuse<GuideSourceAddResponse>(RefusalCodes.GuideSourceKindUnknown, FailureReason.InvalidArgument,
                $"'{request.Kind}' is not a kind of source. Use one of: {string.Join(", ", GuideSourceKind.All.Select(k => k.Id))}.");
        var title = request.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > GuideSourceBlock.MaxTitle || title.Contains('\n') || title.Contains('\r'))
            return Refuse<GuideSourceAddResponse>(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument,
                $"Give the source a title on one line of at most {GuideSourceBlock.MaxTitle} characters.");
        var given = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["author"] = request.Author, ["citation"] = request.Citation, ["edition"] = request.Edition, ["url"] = request.Url,
            ["repo"] = request.Repo, ["revision"] = request.Revision, ["license"] = request.License,
        };
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in given)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var text = value.Trim();
            if (text.Length > GuideSourceBlock.MaxField || text.Contains('\n') || text.Contains('\r'))
                return Refuse<GuideSourceAddResponse>(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument,
                    $"--{key} must be one line of at most {GuideSourceBlock.MaxField} characters.");
            fields[key] = text;
        }
        foreach (var need in kind.Required)
            if (!need.Split('|').Any(fields.ContainsKey))
                return Refuse<GuideSourceAddResponse>(RefusalCodes.GuideSourceFieldMissing, FailureReason.InvalidArgument,
                    $"A {kind.Id} source needs {string.Join(" or ", need.Split('|').Select(key => "--" + key))}. " +
                    (kind.Id == "analyser" ? "Name the repository and the exact revision so the analyser can be run again." : "Give a reviewer a way to find it."));
        var guard = NeedsBaseline<GuideSourceAddResponse>(request.ProjectPath, "stage a source");
        if (guard is not null) return guard;
        var staged = ProposalCommands.StageGuideSource(request.ProjectPath, kind, title, fields,
            string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim(), actor);
        return staged.Succeeded
            ? CommandOutcome<GuideSourceAddResponse>.Success(new GuideSourceAddResponse(staged.Value!.Id, kind.Id, title,
                staged.Value.ListCreated, staged.Value.KindCreated, staged.Value.DraftName, staged.Value.Operations))
            : CommandOutcome<GuideSourceAddResponse>.Refused(staged.Refusal!);
    }

    /// <summary>Stages a citation from a section to a source, as a last paragraph of its Discussion.</summary>
    public static CommandOutcome<GuideSourceLinkResponse> Link(GuideSourceLinkRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var at = request.At?.Trim();
        if (LinkProblem(request.Section, request.Source, at) is { } problem)
            return Refuse<GuideSourceLinkResponse>(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument, problem);
        var guard = GuideBaseline.Guard<GuideSourceLinkResponse>(request.ProjectPath, "cite a source");
        if (guard is not null) return guard;
        var staged = ProposalCommands.StageGuideLinks(request.ProjectPath,
            [new GuideSourceLinkRow(1, request.Section.Trim(), request.Source.Trim(), string.IsNullOrEmpty(at) ? null : at)],
            NamedDraft(request.Draft), actor, numbered: false);
        if (!staged.Succeeded) return CommandOutcome<GuideSourceLinkResponse>.Refused(staged.Refusal!);
        var value = staged.Value!;
        var row = value.Rows.Single();
        return CommandOutcome<GuideSourceLinkResponse>.Success(new GuideSourceLinkResponse(row.Section, row.Abbreviation, row.Source,
            row.Title, row.At, row.Changed ? "staged" : "unchanged", value.DraftName, value.Operations, value.OperationId));
    }

    private static readonly string[] LinkRowKeys = ["section", "source", "at"];

    /// <summary>
    /// Reads a <c>guide source link --batch</c> file: one JSON object per line, blank lines skipped. The first line that
    /// cannot be read comes back as a row with its <see cref="GuideSourceLinkRow.Problem"/>, and nothing after it is read.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<GuideSourceLinkRow>> ParseLinkBatch(string jsonl)
    {
        ArgumentNullException.ThrowIfNull(jsonl);
        var rows = new List<GuideSourceLinkRow>();
        var lines = jsonl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart('\uFEFF').Trim();
            if (line.Length == 0) continue;
            var row = i + 1;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            string? problem = null;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object) problem = "it is not a JSON object";
                else
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (!LinkRowKeys.Contains(property.Name))
                            problem = $"it has the unknown key \"{property.Name}\"; the keys are {string.Join(", ", LinkRowKeys)}";
                        else if (property.Value.ValueKind != JsonValueKind.String)
                            problem = $"\"{property.Name}\" is not a string";
                        else values[property.Name] = property.Value.GetString()!.Trim();
                        if (problem is not null) break;
                    }
            }
            catch (JsonException exception) { problem = "it is not valid JSON: " + exception.Message; }
            // Nothing after an unreadable line can be the earliest bad one, so reading stops there.
            if (problem is not null)
            {
                rows.Add(new GuideSourceLinkRow(row, "", "", Problem: problem));
                break;
            }
            values.TryGetValue("at", out var at);
            rows.Add(new GuideSourceLinkRow(row, values.GetValueOrDefault("section", ""), values.GetValueOrDefault("source", ""),
                string.IsNullOrEmpty(at) ? null : at));
        }
        return CommandOutcome<IReadOnlyList<GuideSourceLinkRow>>.Success(rows);
    }

    /// <summary>Stages every row's citation in one Draft save, or none of them.</summary>
    public static CommandOutcome<GuideSourceLinkBatchResponse> LinkBatch(GuideSourceLinkBatchRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.Rows.Count == 0)
            return Refuse<GuideSourceLinkBatchResponse>(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument,
                "The batch has no rows, so nothing was staged.");
        var rows = request.Rows.Select(row => row with { Section = row.Section.Trim(), Source = row.Source.Trim(), At = row.At?.Trim() is { Length: > 0 } at ? at : null }).ToArray();
        (int Row, Refusal Refusal)? bad = null;
        foreach (var row in rows)
            if ((row.Problem ?? LinkProblem(row.Section, row.Source, row.At)) is { } problem)
            {
                bad = (row.Row, new Refusal(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument, problem.TrimEnd('.') + "."));
                break;
            }
        if (bad is { } first)
        {
            rows = rows.TakeWhile(row => row.Row != first.Row).ToArray();
            if (rows.Length == 0) return RefuseRow<GuideSourceLinkBatchResponse>(first.Row, first.Refusal.Message);
        }
        var guard = GuideBaseline.Guard<GuideSourceLinkBatchResponse>(request.ProjectPath, "cite a source");
        if (guard is not null) return guard;
        // The lines before a bad one are still looked up, since one of them may name an unknown section or source.
        var staged = ProposalCommands.StageGuideLinks(request.ProjectPath, rows, NamedDraft(request.Draft), actor, numbered: true, bad);
        if (!staged.Succeeded) return CommandOutcome<GuideSourceLinkBatchResponse>.Refused(staged.Refusal!);
        var value = staged.Value!;
        return CommandOutcome<GuideSourceLinkBatchResponse>.Success(new GuideSourceLinkBatchResponse(value.DraftName,
            value.Rows.Select(row => new GuideSourceLinkBatchRow(row.Row, row.Section, row.Abbreviation, row.Source, row.Title,
                row.At, row.Changed ? "changed" : "unchanged")).ToArray(), value.Operations));
    }

    private static string? NamedDraft(string? draft) => string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();

    private static string? LinkProblem(string section, string source, string? at)
    {
        if (string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(source))
            return "Name the Guide section and the source: guide source link <section-id> <source>.";
        return at is { Length: > GuideSourceBlock.MaxField } || at?.Contains('\n') == true || at?.Contains('\r') == true
            ? $"--at must be one line of at most {GuideSourceBlock.MaxField} characters."
            : null;
    }

    private static CommandOutcome<T> RefuseRow<T>(int row, string problem) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(RefusalCodes.GuideSourceInvalid, FailureReason.InvalidArgument,
            $"Line {row}: {problem.TrimEnd('.')}. Nothing was staged.",
            new Dictionary<string, string> { ["row"] = row.ToString(System.Globalization.CultureInfo.InvariantCulture) }));

    /// <summary>Lists the sources of the current Baseline with the sections that cite each, a page at a time within the read budget.</summary>
    public static CommandOutcome<GuideSourceListResponse> List(GuideSourceListRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        if (!ResultPaging.TryOffset(request.Cursor, out var offset))
            return Refuse<GuideSourceListResponse>(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor is not one this command returned; use the nextCursor of the previous page.");
        GuideSourceKind? kindFilter = null;
        if (request.Kind is { Length: > 0 } && (kindFilter = GuideSourceKind.Find(request.Kind)) is null)
            return Refuse<GuideSourceListResponse>(RefusalCodes.GuideSourceKindUnknown, FailureReason.InvalidArgument,
                $"'{request.Kind}' is not a kind of source. Use one of: {string.Join(", ", GuideSourceKind.All.Select(k => k.Id))}.");
        Refusal? problem = null;
        var baselineStale = false;
        var read = GuideBaseline.ReadBaseline(request.ProjectPath, (cache, _) =>
        {
            var listWarnings = GdrReader.ListWarnings(cache);
            var sources = GdrSourceReader.Scan(cache);
            var citations = GdrSourceReader.Citations(cache);
            Guid? sectionFilter = null;
            if (request.Section is { Length: > 0 })
            {
                sectionFilter = GdrSectionLookup.FindSection(cache, request.Section)?.Guid;
                if (sectionFilter is null)
                {
                    problem = new Refusal(RefusalCodes.GdrNotFound, FailureReason.NotFound, $"No Grammar Guide section is named '{request.Section}'.");
                    return (GuideSourceListResponse?)null;
                }
            }
            Guid? sourceFilter = null;
            if (request.Source is { Length: > 0 })
            {
                var chosen = GdrSourceReader.Find(sources, request.Source, out var ambiguous);
                if (chosen is null)
                {
                    problem = ambiguous
                        ? new Refusal(RefusalCodes.GuideSourceAmbiguous, FailureReason.Refused, $"Several sources are titled '{request.Source}'. Name one by its id.")
                        : new Refusal(RefusalCodes.GuideSourceNotFound, FailureReason.NotFound, $"No source has the id or title '{request.Source}'.");
                    return null;
                }
                sourceFilter = chosen.Id;
            }
            GuideSourceView View(GdrSource source)
            {
                var cited = citations.Where(c => c.Source == source.Id).Select(c => new GuideSourceCitedBy(
                    CanonicalId.FromGuid(c.Section).Value,
                    cache.ServiceLocator.ObjectRepository.TryGetObject(c.Section, out var section) && section is SIL.LCModel.ICmPossibility possibility
                        ? GdrSectionSupport.NumberOf(cache, possibility) : "", c.At)).ToArray();
                string? Field(string key) => source.Block is { } block && block.Fields.TryGetValue(key, out var value) ? value : null;
                return new GuideSourceView(CanonicalId.FromGuid(source.Id).Value, source.Kind?.Id ?? source.KindLabel, source.Title,
                    Field("citation"), Field("url"), Field("repo"), Field("revision"), Field("author"), Field("edition"), Field("license"),
                    source.Block?.By, source.Block?.Class, cited, source.Block is null ? source.Problem : null);
            }
            var views = sources
                .Where(source => kindFilter is null || source.Kind?.Id == kindFilter.Id)
                .Where(source => sourceFilter is null || source.Id == sourceFilter)
                .Where(source => sectionFilter is null || citations.Any(c => c.Source == source.Id && c.Section == sectionFilter))
                .Select(View).ToList();
            GuideSourceListResponse Cut(int rows)
            {
                var page = views.Skip(offset).Take(rows).ToArray();
                return new GuideSourceListResponse(true, page, views.Count, rows, ResultPaging.NextCursor(offset, page.Length, views.Count)) { Warnings = listWarnings };
            }
            return request.Limit is null ? ReadBudget.Fit(limit, Cut) : Cut(limit);
        }, out var refused, absentWhenNoBaseline: true, onStale: value => baselineStale = value);
        if (refused is not null) return CommandOutcome<GuideSourceListResponse>.Refused(refused);
        if (problem is not null) return CommandOutcome<GuideSourceListResponse>.Refused(problem);
        read ??= new GuideSourceListResponse(false, [], 0, limit)
        {
            Reason = Queries.BaselineAdvice.Missing("No Baseline yet, so the Guide's sources were not read.", request.ProjectPath),
        };
        if (baselineStale) read = read with { Warnings = [StaleBaselineWarning, .. read.Warnings] };
        return CommandOutcome<GuideSourceListResponse>.Success(read);
    }

    internal static readonly string StaleBaselineWarning = "This list reads the Baseline, which is older than the project's last Apply or save, so it may miss sources added since. Run: " +
        Queries.BaselineAdvice.CaptureCommand;

    private static CommandOutcome<T>? NeedsBaseline<T>(string projectPath, string what) where T : class
    {
        var list = GdrQuery.ListWhole(new GdrListRequest(projectPath));
        if (!list.Succeeded) return CommandOutcome<T>.Refused(list.Refusal!);
        return list.Value!.HasBaseline ? null : CommandOutcome<T>.Refused(new Refusal(RefusalCodes.GdrNoBaseline, FailureReason.NotFound,
            Queries.BaselineAdvice.Missing($"This project has no Baseline yet, so it cannot {what}.", projectPath)));
    }

    private static CommandOutcome<T> Refuse<T>(string code, FailureReason reason, string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message));
}
