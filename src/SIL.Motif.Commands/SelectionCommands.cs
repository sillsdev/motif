using SIL.Motif.Host.Baselines;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Reads and changes the project's saved default Selection.</summary>
public static class SelectionCommands
{
    /// <summary>Reads the default Selection saved in the paired project database.</summary>
    public static CommandOutcome<DefaultSelectionResponse> ReadDefault(ReadDefaultSelectionRequest request) =>
        ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<DefaultSelectionResponse>.Success(new(null, false, null)),
            (database, _) =>
        {
            var saved = new NamedSelectionRepository(database).GetDefault();
            var setupSkipped = new ProjectSetupRepository(database).IsSkipped();
            var parsimony = new NamedSelectionRepository(database).GetParsimony();
            return CommandOutcome<DefaultSelectionResponse>.Success(new DefaultSelectionResponse(
                saved is null ? null : Project(saved), setupSkipped, parsimony is null ? null : Project(parsimony)));
        });

    // Names a run is saved under for Motif's own use: retention treats those runs differently.
    private static Refusal? ReservedName(string name) =>
        name.Trim() is var trimmed && (trimmed == SIL.Motif.Worker.Store.NamedSelectionRepository.ReservedName ||
            trimmed == SIL.Motif.Worker.Store.AssessmentRetention.BaselineRowRepairSelection ||
            trimmed == SIL.Motif.Worker.Store.AssessmentRetention.TrialBeforeSelection)
            ? new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument,
                $"The name '{trimmed}' is reserved. Choose another name.")
            : null;

    /// <summary>
    /// Saves the Selection that Parsimony's Text group measures. The Default Selection is neither read nor changed,
    /// so choosing evidence for Parsimony never moves what the project parses and times.
    /// </summary>
    public static CommandOutcome<DefaultSelectionResponse> SetParsimony(SetParsimonySelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                "selection.invalid", FailureReason.InvalidArgument, "A Selection name is required."));
        if (ReservedName(request.Name) is { } reserved) return CommandOutcome<DefaultSelectionResponse>.Refused(reserved);
        if (request.TextIds is { Count: 0 })
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                "selection.empty", FailureReason.InvalidArgument,
                "Choose at least one Text before saving the Parsimony Selection."));

        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var repository = new NamedSelectionRepository(database);
            var name = request.Name.Trim();
            if (request.TextIds is null)
            {
                if (!repository.PointParsimonyAt(name))
                    return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                        RefusalCodes.SelectionNotFound, FailureReason.NotFound,
                        $"No Selection named '{name}' is saved. Name Texts with --texts to create it."));
                return CommandOutcome<DefaultSelectionResponse>.Success(Both(repository));
            }
            if (repository.GetDefault() is { } current && string.Equals(current.Name, name, StringComparison.Ordinal))
                return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                    RefusalCodes.SelectionParsimonyNameIsDefault, FailureReason.Refused,
                    $"'{name}' is the Default Selection, and changing its Texts would change what the project " +
                    "parses. Give the Parsimony Selection its own name."));
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            if (baseline is not null)
            {
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                var texts = reader.Cache.ServiceLocator.GetInstance<SIL.LCModel.ITextRepository>();
                var missing = request.TextIds.Distinct().FirstOrDefault(id => !texts.TryGetObject(id, out _));
                if (missing != Guid.Empty)
                    return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                        "selection.text-not-found", FailureReason.InvalidArgument,
                        $"No Text with GUID '{missing:D}' exists in the current Baseline."));
            }
            var existing = repository.Get(name);
            try
            {
                repository.SetParsimony(name, request.TextIds, [],
                    existing?.Limits ?? new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null),
                    existing?.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return CommandOutcome<DefaultSelectionResponse>.Success(Both(repository));
            }
            catch (SelectionRevisionConflictException exception)
            {
                return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                    "selection.revision-conflict", FailureReason.Refused, exception.Message));
            }
        });
    }

    private static DefaultSelectionResponse Both(NamedSelectionRepository repository) => new(
        repository.GetDefault() is { } current ? Project(current) : null, false, Project(repository.GetParsimony()!));

    /// <summary>Saves named inputs and makes that Selection the default for Assessments.</summary>
    public static CommandOutcome<DefaultSelectionResponse> SetDefault(SetDefaultSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TextIds is null || request.AddedWords is null || string.IsNullOrWhiteSpace(request.Name))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                "selection.invalid", FailureReason.InvalidArgument,
                "A Selection name and non-null Text and word lists are required."));
        if (ReservedName(request.Name) is { } reserved) return CommandOutcome<DefaultSelectionResponse>.Refused(reserved);
        var invalidLimits = request.Limits?.ValidationError();
        if (request.Limits is null || invalidLimits is not null)
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                "selection.invalid-limits", FailureReason.InvalidArgument,
                invalidLimits ?? "A valid Selection limit policy is required."));
        var excluded = (request.ExcludedTextIds ?? []).Distinct().ToArray();
        if (excluded.Any(id => id == Guid.Empty))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                RefusalCodes.SelectionExcludedNotText, FailureReason.InvalidArgument,
                "An excluded Text id is empty. Use an id that `motif texts list` shows.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["project"] = request.ProjectPath }));
        // Exclusion wins, so naming Texts and excluding every one of them leaves none.
        var textsLeft = request.TextIds.Count > 0 ? request.TextIds.Any(id => !excluded.Contains(id)) : excluded.Length > 0;
        if (!textsLeft && request.AddedWords.All(string.IsNullOrWhiteSpace))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                "selection.empty", FailureReason.InvalidArgument,
                request.TextIds.Count > 0 && excluded.Length > 0
                    ? "Every chosen Text is also excluded, and exclusion wins. Choose a Text that is not excluded or add one word before saving the default Selection."
                    : "Choose at least one Text or add one word before saving the default Selection."));

        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var baseline = new BaselineRepository(database).GetCurrentPublished(workspaceKey);
            if (baseline is not null && (request.TextIds.Count > 0 || excluded.Length > 0))
            {
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                var cache = reader.Cache;
                var repository = cache.ServiceLocator.GetInstance<SIL.LCModel.ITextRepository>();
                var missing = request.TextIds.Distinct().FirstOrDefault(id => !repository.TryGetObject(id, out _));
                if (missing != Guid.Empty)
                    return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                        "selection.text-not-found", FailureReason.InvalidArgument,
                        $"No Text with GUID '{missing:D}' exists in the current Baseline."));
                var notText = excluded.FirstOrDefault(id => !repository.TryGetObject(id, out _));
                if (notText != Guid.Empty)
                    return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                        RefusalCodes.SelectionExcludedNotText, FailureReason.InvalidArgument,
                        $"'{notText:D}' is not a Text in the current Baseline, so it cannot be excluded. Use an id that `motif texts list` shows.",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                            { ["textId"] = notText.ToString("D"), ["project"] = request.ProjectPath }));
            }
            try
            {
                var saved = new NamedSelectionRepository(database).SetDefault(request.Name, request.TextIds,
                    request.AddedWords, request.Limits, request.ExpectedRevision, request.WordList, excluded);
                return CommandOutcome<DefaultSelectionResponse>.Success(new DefaultSelectionResponse(Project(saved)));
            }
            catch (SelectionRevisionConflictException exception)
            {
                return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                    "selection.revision-conflict", FailureReason.Refused, exception.Message));
            }
        });
    }

    /// <summary>Changes only the current Default Selection's parsing limits at its expected revision.</summary>
    public static CommandOutcome<NamedSelectionProjection> SetLimits(SetSelectionLimitsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limits = request.Limits;
        var error = limits?.ValidationError();
        if (string.IsNullOrWhiteSpace(request.SelectionName) ||
            string.IsNullOrWhiteSpace(request.ExpectedRevision) || limits is null || error is not null)
            return CommandOutcome<NamedSelectionProjection>.Refused(new Refusal(
                "selection.invalid-limits", FailureReason.InvalidArgument,
                error ?? "A Selection name, expected revision, and valid limits are required."));

        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            try
            {
                return CommandOutcome<NamedSelectionProjection>.Success(
                    Project(new NamedSelectionRepository(database).SetLimits(
                        request.SelectionName, request.ExpectedRevision!, limits)));
            }
            catch (SelectionRevisionConflictException exception)
            {
                return CommandOutcome<NamedSelectionProjection>.Refused(new Refusal(
                    "selection.revision-conflict", FailureReason.Refused, exception.Message));
            }
        });
    }

    private static NamedSelectionProjection Project(NamedSelectionRecord saved) => new(
        saved.Name, saved.TextIds, saved.AddedWords, saved.CreatedUtc, saved.UpdatedUtc,
        saved.Limits, saved.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture))
    {
        WordList = saved.WordList,
        ExcludedTextIds = saved.ExcludedTextIds,
    };
}
