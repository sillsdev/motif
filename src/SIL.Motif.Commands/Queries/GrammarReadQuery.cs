using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Projection.Grammar;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reads typed, authored project grammar objects from the current Baseline.</summary>
public static class GrammarReadQuery
{
    private const int MaximumOffset = 100_000;
    private const int MaximumPageSize = 100;

    /// <summary>Reads one kind of grammar object without opening or changing the live project.</summary>
    public static CommandOutcome<GrammarReadResponse> Query(GrammarReadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind is { } chosen && !Enum.IsDefined(chosen))
            return Invalid("Choose a supported grammar object kind.");
        if (request.Kind is null && (request.Id is not null || request.Query is not null || request.Exact is not null ||
            request.MorphType is not null || request.Stems || request.Recursive || request.Cursor is not null))
            return Invalid("Name a kind to filter or page; with no kind the read returns the counts of every kind.");
        if (request.Id is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Id) || !ObjectId.TryParse(request.Id, out var exactId))
                return Invalid("An exact id must be a canonical entity id or a guid.");
            request = request with { Id = exactId.Value };
        }
        if (request.Id is not null && request.Query is not null)
            return Invalid("Choose either an exact id or a name query, not both.");
        if (request.Id is not null && (request.Exact is not null || request.MorphType is not null))
            return Invalid("An exact id is read on its own; drop the exact form and morph type filters.");
        if (request.Exact is not null && request.Query is not null)
            return Invalid("Choose either an exact form or a name query, not both.");
        if (request.Exact is not null && string.IsNullOrWhiteSpace(request.Exact))
            return Invalid("An exact form cannot be empty.");
        if (request.MorphType is not null && request.Kind != GrammarReadKind.lexical_entry)
            return Invalid("A morph type filter applies to lexical entries only.");
        if ((request.Stems || request.Recursive) && request.Kind != GrammarReadKind.inflection_class)
            return Invalid("Stems and recursive apply to inflection classes only; use kind inflection_class.");
        if (request.Recursive && !request.Stems)
            return Invalid("Recursive widens a stems read to the subclasses; add stems, or drop recursive.");
        if (ValidateAt(request.At, out var proposalId) is { } badAt)
            return CommandOutcome<GrammarReadResponse>.Refused(badAt);
        if (request.CursorOffset() is < 0 or > MaximumOffset)
            return Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned.");
        if (request.Limit is < 1 or > MaximumPageSize)
            return Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"The limit must be between 1 and {MaximumPageSize}.");

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<GrammarReadResponse>.Refused(new Refusal("grammar-read.baseline-missing", FailureReason.NotFound, BaselineAdvice.Missing("There is no Baseline to read project grammar objects from.", request.ProjectPath))),
            (database, project) =>
        {
            if (proposalId is not null)
            {
                var traced = TracedGrammar.Resolve(database, project, proposalId, cancellationToken);
                if (!traced.Succeeded) return CommandOutcome<GrammarReadResponse>.Refused(traced.Refusal!);
                using var after = traced.Value!;
                using var trialReader = BaselineReadCache.Open(after.FwDataPath);
                return Read(trialReader.Cache, request).Map(page => page with
                {
                    At = after.TracedAgainst,
                    AtLabel = after.BuiltFrom,
                });
            }
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return Refused("grammar-read.baseline-missing", FailureReason.NotFound,
                    BaselineAdvice.Missing("The project has no Baseline yet, so its grammar objects cannot be read.", project.FullFwDataPath));
            if (!File.Exists(baseline.FwDataPath))
                return Refused("grammar-read.baseline-unavailable", FailureReason.StoreInconsistent,
                    "The current Baseline file is missing. Capture a new Baseline before reading grammar objects.");

            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var read = Read(reader.Cache, request);
            if (!read.Succeeded) return read;
            var response = read.Value!;
            var projectSave = File.Exists(project.FullFwDataPath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero)
                : (DateTimeOffset?)null;
            return CommandOutcome<GrammarReadResponse>.Success(response with
            {
                Baseline = baseline.Token,
                SourceLastWriteUtc = baseline.SourceLastWriteUtc,
                ProjectLastWriteUtc = projectSave,
                IsStale = projectSave > baseline.SourceLastWriteUtc,
                At = "baseline",
            });
        });
    }

    /// <summary>
    /// Checks a read's <c>at</c> value. Returns the refusal for an empty or malformed value, else null with
    /// <paramref name="proposalId"/> set to the Proposal to read at, or null for the Baseline. The refusal names the
    /// caller's own <paramref name="parameterName"/>.
    /// </summary>
    public static Refusal? ValidateAt(string? at, out string? proposalId, string parameterName = "--at")
    {
        proposalId = string.IsNullOrWhiteSpace(at) || at == "baseline" ? null : at;
        if (at is not null && string.IsNullOrWhiteSpace(at))
            return new Refusal("grammar-read.invalid-request", FailureReason.InvalidArgument,
                $"{parameterName} cannot be empty; give 'baseline' or a Proposal id.");
        if (proposalId is not null && !CanonicalId.TryParse(proposalId, out _))
            return new Refusal("grammar-read.invalid-request", FailureReason.InvalidArgument,
                $"'{at}' is neither 'baseline' nor a Proposal id.");
        return null;
    }

    /// <summary>
    /// Runs <paramref name="read"/> on the grammar after <paramref name="proposalId"/>, and stamps <c>at</c> and <c>atLabel</c> on the result so the copy is not taken for the Baseline.
    /// </summary>
    public static CommandOutcome<JsonObject> ReadAtProposal(string projectPath, string proposalId,
        Func<LcmCache, CommandOutcome<JsonObject>> read, CancellationToken cancellationToken = default) =>
        ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<JsonObject>.Refused(new Refusal("grammar-read.baseline-missing", FailureReason.NotFound,
                BaselineAdvice.Missing("There is no Baseline to read project grammar objects from.", projectPath))),
            (database, project) =>
            {
                var traced = TracedGrammar.Resolve(database, project, proposalId, cancellationToken);
                if (!traced.Succeeded) return CommandOutcome<JsonObject>.Refused(traced.Refusal!);
                using var after = traced.Value!;
                using var trialReader = BaselineReadCache.Open(after.FwDataPath);
                return read(trialReader.Cache).Map(result =>
                {
                    result["at"] = after.TracedAgainst;
                    result["atLabel"] = after.BuiltFrom;
                    return result;
                });
            });

    private static CommandOutcome<GrammarReadResponse> Read(LcmCache cache, GrammarReadRequest request)
    {
        if (request.MorphType is not null &&
            GrammarReadProjectionBuilder.UnknownMorphTypes(cache, request.MorphType) is { Count: > 0 } unknown)
            return Invalid($"Unknown morph type {string.Join(", ", unknown.Select(name => $"'{name}'"))}. " +
                $"Morph types are: {string.Join(", ", GrammarReadProjectionBuilder.MorphTypeNames(cache))}.");
        var response = GrammarReadProjectionBuilder.Build(cache, request);
        if (request.Stems && response.Total != 1)
            return Invalid(response.Total == 0
                ? "No inflection class matched, so there are no stems to read. List the classes with kind inflection_class and no stems."
                : $"Stems are read for one class, and {response.Total} classes matched: " +
                    string.Join(", ", response.Items.Take(5).Cast<GrammarInflectionClassRead>()
                        .Select(item => $"{item.Name} ({item.Category?.Name}) {item.Id}")) +
                    (response.Total > 5 ? ", and more" : string.Empty) + ". Give the id of one as id.");
        return CommandOutcome<GrammarReadResponse>.Success(response);
    }

    private static CommandOutcome<GrammarReadResponse> Invalid(string message) =>
        Refused("grammar-read.invalid-request", FailureReason.InvalidArgument, message);

    private static CommandOutcome<GrammarReadResponse> Refused(string code, FailureReason reason, string message) =>
        CommandOutcome<GrammarReadResponse>.Refused(new Refusal(code, reason, message));
}
