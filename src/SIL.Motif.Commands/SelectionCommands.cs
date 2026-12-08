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
        if (string.Equals(request.Name.Trim(), RegressionSelectionRepository.Name, StringComparison.Ordinal))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument,
                "The name 'regression' belongs to the Regression Selection. Choose another name."));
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

    /// <summary>
    /// Reads the project's Regression Selection: its words in ordinal order of their NFD form, the Active and Dormant counts
    /// of the whole Selection, the word limit and the headroom under it. It changes nothing and invents no word: a project
    /// with no Regression Selection says so and names the command that creates one.
    /// </summary>
    public static CommandOutcome<RegressionSelectionResponse> ReadRegression(ReadRegressionSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = request.State switch
        {
            null => null,
            _ when string.Equals(request.State, "active", StringComparison.Ordinal) => "Active",
            _ when string.Equals(request.State, "dormant", StringComparison.Ordinal) => "Dormant",
            _ => string.Empty
        };
        if (state == string.Empty)
            return CommandOutcome<RegressionSelectionResponse>.Refused(new Refusal(
                RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument,
                "The state must be 'active' or 'dormant'."));
        var addVerb = CommandCatalog.All.Single(command => command.RequestType == typeof(AddRegressionWordsRequest)).Name;
        var none = new RegressionSelectionResponse(false, request.State, [], 0, 0, RegressionSelectionRepository.DefaultLimit,
            RegressionSelectionRepository.DefaultLimit,
            $"This project has no Regression Selection. Create it with `{addVerb} <words> --reason <reason>`; no word is assumed.",
            request.History ? [] : null);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, CommandOutcome<RegressionSelectionResponse>.Success(none),
            (database, project) =>
        {
            var repository = new RegressionSelectionRepository(database);
            var stored = repository.Get();
            if (stored is null) return CommandOutcome<RegressionSelectionResponse>.Success(none);
            var active = stored.Words.Count(word => word.State == "Active");
            var shown = stored.Words.Where(word => state is null || word.State == state).ToArray();
            var words = shown
                .Select(word => new RegressionWordProjection(word.Word, word.State, word.AddedSource, word.AddedBy, word.AddedUtc,
                    word.AddedReason, word.SetAsideUtc, word.SetAsideReason,
                    request.Objects ? word.GrammarObjects.Concat(DerivedItems(word)).Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal).ToArray() : null,
                    word.ResultChangedUtc, word.ParseState,
                    request.Objects ? (word.DerivedObjects ?? []).Where(source => source.UnresolvedAt is not null)
                        .Select(source => new RegressionUnresolvedProjection(source.Source, source.UnresolvedAt!)).ToArray() : null)).ToArray();
            return CommandOutcome<RegressionSelectionResponse>.Success(new RegressionSelectionResponse(
                true, request.State, words, active, stored.Words.Count - active, stored.Limit, stored.Limit - active, null,
                request.History
                    ? repository.History(request.Word).Select(row => new RegressionEditProjection(row.Utc, row.EditedBy, row.Kind,
                        row.Operation, row.Word, row.Reason)).ToArray()
                    : null,
                request.Objects ? RegressionGrammarObjects.UnavailableKinds : null, request.Objects ? ObjectsNote : null));
        });
    }

    private const string ObjectsNote = "Entry, inflection-class, feature, slot-declared and template-declared objects are declared on " +
        "the MSAs and were resolved when a Baseline was last published; they are not what the parse filled. A word parsed since " +
        "lists them after the next publish. An unresolved object no longer resolves; its earlier objects are kept.";

    private static IEnumerable<string> DerivedItems(RegressionWordRecord word) =>
        (word.DerivedObjects ?? []).SelectMany(source => source.Items);

    /// <summary>Saves named inputs and makes that Selection the default for Assessments.</summary>
    public static CommandOutcome<DefaultSelectionResponse> SetDefault(SetDefaultSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TextIds is null || request.AddedWords is null || string.IsNullOrWhiteSpace(request.Name))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                "selection.invalid", FailureReason.InvalidArgument,
                "A Selection name and non-null Text and word lists are required."));
        if (string.Equals(request.Name.Trim(), RegressionSelectionRepository.Name, StringComparison.Ordinal))
            return CommandOutcome<DefaultSelectionResponse>.Refused(new Refusal(
                RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument,
                "The name 'regression' belongs to the Regression Selection. Choose another name."));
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
