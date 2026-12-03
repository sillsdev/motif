using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Projection;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Finds lexical entries in the current Baseline. The CLI's <c>lexicon find</c> and the MCP tool <c>motif_lexicon_find</c>
/// both run <see cref="ReadPage"/>, so a filter means the same in each.
/// </summary>
public static class LexiconFindCommand
{
    /// <summary>The most entries one page returns.</summary>
    public const int MaximumPageSize = 1_000_000;

    /// <summary>The largest offset a page may start at.</summary>
    public const int MaximumOffset = 10_000_000;

    /// <summary>Reads one page for the CLI, always with forms and inflection classes on each entry.</summary>
    public static CommandOutcome<JsonObject> Find(LexiconFindRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Open(request.ProjectPath, request.At, (cache, stamp) =>
            Page(cache, request).Map(page => { stamp(page); return page; }), cancellationToken);
    }

    /// <summary>
    /// Reads one page per request from a single open copy of the Baseline, so a lane asking many cheap questions pays the
    /// cost of opening the project once. Each request keeps its own outcome; the project and <c>at</c> come from the first.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<CommandOutcome<JsonObject>>> FindMany(
        string projectPath, string? at, IReadOnlyList<LexiconFindRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        return Open(projectPath, at, (cache, stamp) =>
        {
            var pages = requests.Select(request => Page(cache, request).Map(page => { stamp(page); return page; })).ToList();
            return CommandOutcome<IReadOnlyList<CommandOutcome<JsonObject>>>.Success(pages);
        }, cancellationToken);
    }

    /// <summary>One line of a batch: the query as asked, and either the request it names or why that line cannot run.</summary>
    /// <param name="Query">The line as given, echoed back as <c>query</c>.</param>
    /// <param name="Request">The request the line names, or null when <paramref name="Bad"/> says why not.</param>
    /// <param name="Bad">The refusal for a line that is malformed, names an unknown filter or has a malformed value.</param>
    public sealed record BatchSlot(JsonNode Query, LexiconFindRequest? Request, Refusal? Bad);

    /// <summary>The refusal for batch line <paramref name="number"/>, which <paramref name="problem"/> describes.</summary>
    public static Refusal BadBatchLine(int number, string problem) =>
        new(RefusalCodes.LexiconFindInvalidRequest, FailureReason.InvalidArgument, $"--batch line {number} {problem}.");

    /// <summary>
    /// Answers every line of a batch from one open of the Baseline: one object per slot, in order, holding <c>query</c> and
    /// either <c>result</c> or <c>refusal</c>. A bad line is answered in place and the batch goes on.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<JsonObject>> FindBatch(string projectPath, string? at, IReadOnlyList<BatchSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var requests = slots.Where(slot => slot.Bad is null).Select(slot => slot.Request! with { At = at }).ToList();
        var outcome = FindMany(projectPath, at, requests);
        if (!outcome.Succeeded) return CommandOutcome<IReadOnlyList<JsonObject>>.Refused(outcome.Refusal!);
        var next = 0;
        var lines = new List<JsonObject>();
        foreach (var slot in slots)
        {
            var line = new JsonObject { ["query"] = slot.Query };
            var answer = slot.Bad is null ? outcome.Value![next++] : null;
            var refused = slot.Bad ?? answer!.Refusal;
            if (refused is null) line["result"] = answer!.Value;
            else line["refusal"] = new JsonObject { ["code"] = refused.Code, ["message"] = refused.Message };
            lines.Add(line);
        }
        return CommandOutcome<IReadOnlyList<JsonObject>>.Success(lines);
    }

    private static CommandOutcome<JsonObject> Page(LcmCache cache, LexiconFindRequest request)
    {
        if (Validate(request) is { } refusal) return CommandOutcome<JsonObject>.Refused(refusal);
        var filter = new LexiconFilter(request.Query, request.MorphTypes, request.Affix, request.Category, request.Headword,
            request.HeadwordContains, request.HasGloss, request.Exact, request.FormRegex, request.Suffix, request.InflectionClass,
            request.Environment, request.StemName, request.UsedBy, request.ClassRestricted);
        return ReadPage(cache, filter, request.Limit, request.CursorOffset(), detailed: false, withForms: true, request.IdFormat, withAllomorphs: request.Detail);
    }

    /// <summary>The refusal for a request whose page, pattern or text is unusable, or null when it can run.</summary>
    public static Refusal? Validate(LexiconFindRequest request)
    {
        if (request.CursorOffset() is < 0 or > MaximumOffset)
            return PagingRefusal("The cursor must be the nextCursor a previous page returned.");
        if (request.Limit is < 1 or > MaximumPageSize)
            return PagingRefusal($"The limit must be between 1 and {MaximumPageSize}.");
        if (request.FormRegex is { } composable)
        {
            try { _ = PatternNormalization.Pattern(composable); }
            catch (QueryRefusalException refused) { return refused.Refusal; }
        }
        if (request.FormRegex is { } pattern && LexiconFilter.RegexProblem(pattern) is { } problem)
            return InvalidRefusal($"--form-regex is not a valid regular expression: {problem}");
        if (request.Exact is not null && string.IsNullOrWhiteSpace(request.Exact))
            return InvalidRefusal("An exact form cannot be empty.");
        return null;
    }

    private static CommandOutcome<T> Open<T>(string projectPath, string? at,
        Func<LcmCache, Action<JsonObject>, CommandOutcome<T>> use, CancellationToken cancellationToken) where T : class
    {
        if (GrammarReadQuery.ValidateAt(at, out var proposalId) is { } badAt)
            return CommandOutcome<T>.Refused(badAt);
        return ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<T>.Refused(new Refusal(RefusalCodes.LexiconFindBaselineMissing, FailureReason.NotFound,
                BaselineAdvice.Missing("There is no Baseline to read the lexicon from.", projectPath))),
            (database, project) =>
            {
                if (proposalId is not null)
                {
                    var traced = TracedGrammar.Resolve(database, project, proposalId, cancellationToken);
                    if (!traced.Succeeded) return CommandOutcome<T>.Refused(traced.Refusal!);
                    using var after = traced.Value!;
                    using var trialReader = BaselineReadCache.Open(after.FwDataPath);
                    return use(trialReader.Cache, page =>
                    {
                        page["at"] = after.TracedAgainst;
                        page["atLabel"] = after.BuiltFrom;
                    });
                }
                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null)
                    return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.LexiconFindBaselineMissing,
                        FailureReason.NotFound, BaselineAdvice.Missing("The project has no Baseline yet, so its lexicon cannot be read.", project.FullFwDataPath)));
                if (!File.Exists(baseline.FwDataPath))
                    return CommandOutcome<T>.Refused(new Refusal(RefusalCodes.LexiconFindBaselineUnavailable,
                        FailureReason.StoreInconsistent, "The current Baseline file is missing. Capture a new Baseline before reading the lexicon."));
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                return use(reader.Cache, page =>
                {
                    page["at"] = "baseline";
                    page["source"] = ProjectionJson.ToNode(new BaselineReadSource(
                        baseline.Token, baseline.SourceLastWriteUtc, baseline.PublishedUtc));
                });
            });
    }

    /// <summary>
    /// One page of <paramref name="filter"/> from an open Baseline copy, refusing an unknown morph type or a pattern that
    /// takes too long. This is the one implementation the MCP tool and the CLI verb share.
    /// </summary>
    public static CommandOutcome<JsonObject> ReadPage(LcmCache cache, LexiconFilter filter, int limit, int offset,
        bool detailed, bool withForms = false, LexiconIdFormat idFormat = LexiconIdFormat.Canonical, bool withAllomorphs = false)
    {
        if (filter.MorphTypesOrNull is { Count: > 0 } types &&
            GrammarReadProjectionBuilder.UnknownMorphTypes(cache, string.Join(",", types)) is { Count: > 0 } unknown)
            return Invalid(RefusalCodes.GrammarReadInvalidRequest,
                $"Unknown morph type {string.Join(", ", unknown.Select(name => $"'{name}'"))}. " +
                $"Morph types are: {string.Join(", ", GrammarReadProjectionBuilder.MorphTypeNames(cache))}.");
        if (filter.AmbiguousUsedBy(cache) is { Count: > 0 } candidates)
            return Invalid(RefusalCodes.LexiconUsedByAmbiguous,
                $"--used-by '{filter.UsedBy}' names more than one slot or template: {string.Join("; ", candidates)}. Pass the id of one of them.");
        JsonObject page;
        try { page = LexiconReader.Read(cache, filter, limit, offset, detailed, withForms, withAllomorphs); }
        catch (RegexMatchTimeoutException)
        {
            return Invalid($"--form-regex took longer than {LexiconFilter.RegexTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds on one form; simplify the pattern.");
        }
        if (idFormat == LexiconIdFormat.Guid) ConvertIds(page);
        return CommandOutcome<JsonObject>.Success(page);
    }

    // Canonical ids sit under "id" and "morphTypeId" keys at any depth; a guid spelling replaces each in place.
    private static void ConvertIds(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (key is "id" or "morphTypeId" && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) &&
                        CanonicalId.TryParse(text, out var id))
                        obj[key] = id.ToGuid().ToString("D", CultureInfo.InvariantCulture);
                    else
                        ConvertIds(obj[key]);
                }
                break;
            case JsonArray array:
                foreach (var item in array) ConvertIds(item);
                break;
        }
    }

    private static Refusal PagingRefusal(string message) =>
        new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);

    private static Refusal InvalidRefusal(string message) =>
        new(RefusalCodes.LexiconFindInvalidRequest, FailureReason.InvalidArgument, message);

    private static CommandOutcome<JsonObject> Invalid(string message) => CommandOutcome<JsonObject>.Refused(InvalidRefusal(message));

    private static CommandOutcome<JsonObject> Invalid(string code, string message) =>
        CommandOutcome<JsonObject>.Refused(new Refusal(code, FailureReason.InvalidArgument, message));
}
