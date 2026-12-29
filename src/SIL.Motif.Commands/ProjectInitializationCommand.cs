using SIL.Motif.Host;
using System.Linq;
using SIL.Motif.Projection;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Operations;
using SIL.LCModel.Infrastructure;
using SIL.Motif.LiveHost.HumanJudgments;
using SIL.Motif.LiveHost.Issues;
using System.Threading;

namespace SIL.Motif.Commands;

/// <summary>Prepares a FieldWorks project for Motif human judgments after explicit confirmation.</summary>
/// <remarks>
/// Installs Motif's reserved custom-field definitions, adds the template lists the project lacks altogether, and names
/// HC as the parser when the project names none.
/// It leaves <c>LanguageProject.HomographWs</c> untouched;
/// a missing or non-vernacular value is reported by <c>grammar check</c> and repaired by
/// <c>compose-set-homograph-ws</c>.
/// </remarks>
public static class ProjectInitializationCommand
{
    /// <summary>The exact confirmation sentence accepted by both Motif front ends.</summary>
    public const string ConfirmationPhrase =
        "Initialize this project to work with Motif Proposals, setting its parser to HermitCrab if it names none?";

    /// <summary>Initializes a project using the installation's configured worker root.</summary>
    public static CommandOutcome<ProjectInitializationResponse> Initialize(ProjectInitializationRequest request) =>
        Initialize(request, SIL.Motif.Worker.RunnerOptions.ResolveRoot(), new FwDataProjectLoader());

    /// <summary>Initializes a project using an explicit root and optional loader for controlled callers.</summary>
    public static CommandOutcome<ProjectInitializationResponse> Initialize(
        ProjectInitializationRequest request,
        string workerRoot,
        FwDataProjectLoader? loader = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(request.Confirmation, ConfirmationPhrase, StringComparison.Ordinal))
            return Refused(
                "initialization.confirmation-required", FailureReason.InvalidArgument,
                $"Confirm this action with: {ConfirmationPhrase}",
                ("confirmation", request.Confirmation));
        if (cancellationToken.IsCancellationRequested)
            return CancellationRefusal(request.ProjectPath);
        if (string.IsNullOrWhiteSpace(request.ProjectPath) || string.IsNullOrWhiteSpace(workerRoot))
            return Refused("project.invalid", FailureReason.InvalidArgument,
                "A project path and Motif worker root are required.");

        string projectPath;
        string recoveryCopyPath;
        try
        {
            projectPath = MachineScope.FullPath(request.ProjectPath);
            if (!File.Exists(projectPath))
                return Refused("project.not-found", FailureReason.NotFound,
                    $"Project file not found: '{Path.GetFileName(projectPath)}'.", ("fwDataPath", projectPath));
            recoveryCopyPath = ProjectInitializationRecovery.GetRecoveryCopyPath(projectPath, workerRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Refused("project.invalid", FailureReason.InvalidArgument, "Motif could not use the project path.",
                ("fwDataPath", request.ProjectPath), ("exceptionDetail", exception.Message));
        }

        loader ??= new FwDataProjectLoader();

        // Held from before the load to after the verify, so no other writer's change is lost under this save.
        var (lease, leaseRefusal) = ProjectLeaseRefusal.Acquire(projectPath);
        if (lease is null) return CommandOutcome<ProjectInitializationResponse>.Refused(leaseRefusal!);
        using var _ = lease;

        LcmCache? cache;
        try
        {
            cache = loader.LoadCacheForWrite(projectPath, lease);
        }
        catch (ProjectStartupBusyException failure)
        {
            return CommandOutcome<ProjectInitializationResponse>.Refused(failure.ToRefusal());
        }
        catch (ProjectModelOlderException exception)
        {
            return CommandOutcome<ProjectInitializationResponse>.Refused(ProjectLeaseRefusal.OlderModel(projectPath, exception));
        }
        catch (LcmFileLockedException)
        {
            return ProjectLockedRefusal(projectPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
            LcmInitializationException || (exception is ProjectWritingSystemsUnavailableException && File.Exists(recoveryCopyPath)))
        {
            if (File.Exists(recoveryCopyPath))
                return UnknownOutcome(projectPath, recoveryCopyPath,
                    "Motif could not reopen the saved project after an initialization attempt.", exception.Message);
            return Refused("project.unloadable", FailureReason.Refused,
                "Motif could not establish ownership of and read the saved project.",
                ("fwDataPath", projectPath), ("exceptionDetail", exception.Message));
        }

        HumanJudgmentFieldInspection initialInspection;
        MotifIssueSchemaState initialIssueState;
        bool namesNoParser;
        try
        {
            namesNoParser = NamesNoParser(cache);
            initialInspection = HumanJudgmentFieldDefinition.Inspect(cache);
            initialIssueState = MotifIssueSchema.Inspect(cache);
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException ||
            File.Exists(recoveryCopyPath))
        {
            cache.Dispose();
            if (File.Exists(recoveryCopyPath))
                return UnknownOutcome(projectPath, recoveryCopyPath,
                    "Motif could not inspect the saved judgment field after an initialization attempt.", exception.Message);
            return Refused("project.unloadable", FailureReason.Refused,
                "Motif could not inspect the saved project's custom-field definitions.",
                ("fwDataPath", projectPath), ("exceptionDetail", exception.Message));
        }

        if (initialInspection.State == HumanJudgmentFieldState.Compatible &&
            initialIssueState == MotifIssueSchemaState.Compatible && !namesNoParser &&
            FieldWorksTemplate.MissingLists(cache).Count == 0 &&
            !(request.AddSemanticDomains && !FieldWorksTemplate.HasSemanticDomains(cache)))
        {
            var parserWarning = ParserWarning(cache, projectPath);
            var domainsNote = !FieldWorksTemplate.HasSemanticDomains(cache) ? SemanticDomainsNotes.Missing(projectPath)
                : request.AddSemanticDomains ? SemanticDomainsNotes.LeftAsItIs : null;
            cache.Dispose();
            var retainedCopy = DeleteVerifiedRecoveryCopy(recoveryCopyPath) ? null : ExistingRecoveryPath(recoveryCopyPath);
            return CommandOutcome<ProjectInitializationResponse>.Success(
                new ProjectInitializationResponse("already-initialized", InstalledDefinitionNames,
                    retainedCopy) { ParserWarning = parserWarning, SemanticDomainsNote = domainsNote });
        }
        if (initialInspection.State is HumanJudgmentFieldState.Incompatible or HumanJudgmentFieldState.Ambiguous
            or HumanJudgmentFieldState.OldFormat ||
            initialIssueState is MotifIssueSchemaState.Incompatible or MotifIssueSchemaState.Ambiguous)
        {
            cache.Dispose();
            var retainedRecoveryCopy = ExistingRecoveryPath(recoveryCopyPath);
            if (retainedRecoveryCopy is not null)
            {
                try
                {
                    if (!ProjectInitializationRecovery.MatchesCurrentProject(projectPath, retainedRecoveryCopy))
                        return UnknownOutcome(projectPath, retainedRecoveryCopy,
                            "The saved project changed after an initialization attempt and now has an incompatible or ambiguous reserved field.");
                }
                catch (Exception exception)
                {
                    return UnknownOutcome(projectPath, retainedRecoveryCopy,
                        "Motif could not compare the saved project with its initialization recovery copy.", exception.Message);
                }
            }
            return initialInspection.State is HumanJudgmentFieldState.Compatible or HumanJudgmentFieldState.Missing
                ? IssueSchemaRefusal(initialIssueState, projectPath, retainedRecoveryCopy)
                : DefinitionRefusal(initialInspection, projectPath, retainedRecoveryCopy);
        }
        if (cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Count == 0)
        {
            cache.Dispose();
            return Refused("initialization.analysis-writing-system-required", FailureReason.Refused,
                "Configure an analysis writing system in FieldWorks before initializing this project.",
                ("fwDataPath", projectPath));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            cache.Dispose();
            return CancellationRefusal(projectPath);
        }

        // A finished initialization's left-over copy does not guard this write, which makes its own.
        if (initialInspection.State == HumanJudgmentFieldState.Compatible &&
            initialIssueState == MotifIssueSchemaState.Compatible)
            DeleteVerifiedRecoveryCopy(recoveryCopyPath);

        try
        {
            if (File.Exists(recoveryCopyPath))
            {
                if (!ProjectInitializationRecovery.MatchesCurrentProject(projectPath, recoveryCopyPath))
                {
                    cache.Dispose();
                    return UnknownOutcome(projectPath, recoveryCopyPath,
                        "A previous initialization attempt left a recovery copy, and the saved project has changed since it was made.");
                }
            }
            else
            {
                ProjectInitializationRecovery.CreateOriginalCopy(projectPath, recoveryCopyPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            cache.Dispose();
            return Refused("initialization.recovery-copy-failed", FailureReason.Refused,
                "Motif could not make and verify a private recovery copy, so it did not change the project.",
                ("fwDataPath", projectPath), ("exceptionDetail", exception.Message));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            cache.Dispose();
            var retainedCopy = DeleteVerifiedRecoveryCopy(recoveryCopyPath)
                ? null
                : ExistingRecoveryPath(recoveryCopyPath);
            return CancellationRefusal(projectPath, retainedCopy);
        }

        Exception? writeFailure = null;
        IReadOnlyList<string> listsAdded = [];
        var addingDomains = false;
        try
        {
            FwDataProjectLoader.RequireProjectPath(cache, projectPath);
            HumanJudgmentFieldDefinition.CreateDefinition(cache);
            MotifIssueSchema.Create(cache);
            if (namesNoParser) SetHermitCrab(cache);
            listsAdded = FieldWorksTemplate.MissingLists(cache);
            addingDomains = request.AddSemanticDomains && !FieldWorksTemplate.HasSemanticDomains(cache);
            if (listsAdded.Count > 0 || addingDomains)
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    if (listsAdded.Count > 0) loader.AddMissingLists(cache);
                    if (addingDomains) FieldWorksTemplate.AddSemanticDomains(cache);
                });
            if (addingDomains) listsAdded = [.. listsAdded, FieldWorksTemplate.SemanticDomainListName];
            loader.Save(cache, projectPath);
        }
        catch (Exception exception)
        {
            writeFailure = exception;
        }

        try
        {
            cache.Dispose();
        }
        catch (Exception exception)
        {
            writeFailure ??= exception;
        }

        var verified = VerifyAfterAttempt(
            projectPath, recoveryCopyPath, loader, writeFailure, namesNoParser, addingDomains);
        if (!verified.Succeeded) return verified;
        var response = verified.Value!;
        if (listsAdded.Count > 0) response = response with { ListsAdded = listsAdded };
        if (addingDomains) response = response with { SemanticDomainsNote = SemanticDomainsNotes.Licence };
        else if (request.AddSemanticDomains && response.SemanticDomainsNote is null)
            response = response with { SemanticDomainsNote = SemanticDomainsNotes.LeftAsItIs };
        return CommandOutcome<ProjectInitializationResponse>.Success(response);
    }

    private static bool NamesNoParser(LcmCache cache) =>
        cache.LangProject.MorphologicalDataOA is { } morphology &&
        ActiveParserParameters.TryReadStored(morphology.ParserParameters, out var stored) && stored is null;

    private static void SetHermitCrab(LcmCache cache)
    {
        var morphology = cache.LangProject.MorphologicalDataOA;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            morphology.ParserParameters = ActiveParserParameters.Write(
                morphology.ParserParameters, ActiveParserParameters.HermitCrab));
    }

    private static string? ParserWarning(LcmCache cache, string projectPath) =>
        ActiveParserWarning.For(SIL.Motif.Host.Texts.ProjectSummaryReader.ReadActiveParser(cache), projectPath);

    private static CommandOutcome<ProjectInitializationResponse> ProjectLockedRefusal(string projectPath) =>
        Refused(RefusalCodes.ProjectInUse, FailureReason.Busy,
            ProjectStoreCommand.ProjectInUseMessage(projectPath, "initialize the project"),
            ("fwDataPath", projectPath));

    private static CommandOutcome<ProjectInitializationResponse> CancellationRefusal(
        string projectPath, string? recoveryCopyPath = null) =>
        Refused("initialization.cancelled", FailureReason.Cancelled,
            "Project initialization was cancelled before the field definition changed." +
            RestoreStepIfRetained(projectPath, recoveryCopyPath),
            ("fwDataPath", projectPath), ("recoveryCopyPath", recoveryCopyPath));

    private static string RestoreStepIfRetained(string projectPath, string? recoveryCopyPath) =>
        recoveryCopyPath is null
            ? string.Empty
            : " " + ProjectInitializationRecovery.RestoreStep(Path.GetFileName(projectPath), Path.GetFileName(recoveryCopyPath));

    private static CommandOutcome<ProjectInitializationResponse> VerifyAfterAttempt(
        string projectPath,
        string recoveryCopyPath,
        FwDataProjectLoader loader,
        Exception? writeFailure,
        bool settingParser,
        bool addingDomains)
    {
        LcmCache verifiedCache;
        try
        {
            verifiedCache = loader.LoadCache(projectPath);
        }
        catch (Exception exception)
        {
            return UnknownOutcome(projectPath, recoveryCopyPath,
                exception is ProjectWritingSystemsUnavailableException
                    ? "Motif could not reopen the saved project because WritingSystemStore is unavailable."
                    : "Motif could not reopen the saved project to establish the initialization result.",
                writeFailure is null ? exception.Message : writeFailure.Message + " " + exception.Message);
        }

        HumanJudgmentFieldInspection inspection;
        MotifIssueSchemaState issueState;
        bool parserMissing;
        bool listsMissing;
        bool hasDomains;
        string? parserWarning;
        try
        {
            parserMissing = NamesNoParser(verifiedCache);
            hasDomains = FieldWorksTemplate.HasSemanticDomains(verifiedCache);
            listsMissing = FieldWorksTemplate.MissingLists(verifiedCache).Count > 0 || (addingDomains && !hasDomains);
            parserWarning = ParserWarning(verifiedCache, projectPath);
            inspection = HumanJudgmentFieldDefinition.Inspect(verifiedCache);
            issueState = MotifIssueSchema.Inspect(verifiedCache);
        }
        catch (Exception exception)
        {
            verifiedCache.Dispose();
            return UnknownOutcome(projectPath, recoveryCopyPath,
                "Motif reopened the project but could not verify its reserved field.", exception.Message);
        }

        try
        {
            verifiedCache.Dispose();
        }
        catch (Exception exception)
        {
            return UnknownOutcome(projectPath, recoveryCopyPath,
                "Motif could not close the verification cache cleanly.", exception.Message);
        }

        if (inspection.State == HumanJudgmentFieldState.Compatible && issueState == MotifIssueSchemaState.Compatible &&
            !parserMissing && !listsMissing && writeFailure is null)
        {
            var retainedCopy = DeleteVerifiedRecoveryCopy(recoveryCopyPath) ? null : ExistingRecoveryPath(recoveryCopyPath);
            return CommandOutcome<ProjectInitializationResponse>.Success(
                new ProjectInitializationResponse("initialized", InstalledDefinitionNames, retainedCopy)
                {
                    ActiveParserSet = settingParser ? ActiveParserParameters.HermitCrab : null,
                    ParserWarning = parserWarning,
                    SemanticDomainsNote = hasDomains ? null : SemanticDomainsNotes.Missing(projectPath),
                });
        }

        if (inspection.State == HumanJudgmentFieldState.Missing || issueState == MotifIssueSchemaState.Missing ||
            parserMissing || listsMissing || writeFailure is not null)
        {
            try
            {
                if (ProjectInitializationRecovery.MatchesCurrentProject(projectPath, recoveryCopyPath))
                {
                    var retainedCopy = DeleteVerifiedRecoveryCopy(recoveryCopyPath)
                        ? null
                        : ExistingRecoveryPath(recoveryCopyPath);
                    return Refused("initialization.not-saved", FailureReason.Refused,
                        "The project remains unchanged and Motif did not initialize it. Correct the reported save problem and retry." +
                        RestoreStepIfRetained(projectPath, retainedCopy),
                        ("fwDataPath", projectPath), ("exceptionDetail", writeFailure?.Message),
                        ("recoveryCopyPath", retainedCopy));
                }
            }
            catch (Exception exception)
            {
                return UnknownOutcome(projectPath, recoveryCopyPath,
                    "Motif could not compare the saved project with its recovery copy after the save attempt.", exception.Message);
            }
        }

        var reason = inspection.State switch
        {
            HumanJudgmentFieldState.Ambiguous => "The saved project contains multiple reserved judgment definitions.",
            HumanJudgmentFieldState.Incompatible => "The saved project contains an incompatible reserved judgment definition.",
            HumanJudgmentFieldState.OldFormat => "The saved project holds judgments in the old format.",
            _ => "The saved project differs from its recovery copy, but is not completely initialized.",
        };
        return UnknownOutcome(projectPath, recoveryCopyPath, reason, writeFailure?.Message);
    }

    private static CommandOutcome<ProjectInitializationResponse> DefinitionRefusal(
        HumanJudgmentFieldInspection inspection,
        string projectPath,
        string? recoveryCopyPath = null)
    {
        var definitions = string.Join("; ", inspection.Definitions.Select(definition => definition.Description));
        var recoveryMessage = recoveryCopyPath is null
            ? string.Empty
            : " Keep the retained recovery copy at '" + Path.GetFileName(recoveryCopyPath) + "' while resolving the schema. " +
                ProjectInitializationRecovery.RestoreStep(Path.GetFileName(projectPath), Path.GetFileName(recoveryCopyPath));
        if (inspection.State == HumanJudgmentFieldState.OldFormat)
            return Refused("judgment.old-format", FailureReason.Refused,
                SIL.Motif.Projection.HumanJudgments.HumanJudgmentFieldResolver.OldFormatMessage + recoveryMessage,
                ("fwDataPath", projectPath), ("definitions", definitions), ("recoveryCopyPath", recoveryCopyPath));

        if (inspection.State == HumanJudgmentFieldState.Ambiguous)
            return Refused("judgment.field-ambiguous", FailureReason.Refused,
                "The project has multiple definitions named " + HumanJudgmentFieldDefinition.InternalName + " or " +
                HumanJudgmentFieldDefinition.IdInternalName + ": " + definitions +
                ". Resolve this schema conflict in FieldWorks before rerunning project initialization." + recoveryMessage,
                ("fwDataPath", projectPath), ("definitions", definitions), ("recoveryCopyPath", recoveryCopyPath));

        return Refused("judgment.field-incompatible", FailureReason.Refused,
            "A reserved judgment field has an incompatible schema: " + definitions +
            ". The required schema is a String on RnGenericRec with the analysis writing-system selector and no destination or list. " +
            "Resolve it deliberately in FieldWorks before rerunning project initialization." + recoveryMessage,
            ("fwDataPath", projectPath), ("definitions", definitions), ("recoveryCopyPath", recoveryCopyPath));
    }

    private static readonly string InstalledDefinitionNames = HumanJudgmentFieldDefinition.AllInternalNames + ", " +
        string.Join(", ", MotifIssueSchema.Fields.Select(field => field.Name));

    private static CommandOutcome<ProjectInitializationResponse> IssueSchemaRefusal(
        MotifIssueSchemaState state, string projectPath, string? recoveryCopyPath)
    {
        var recoveryMessage = recoveryCopyPath is null
            ? string.Empty
            : " Keep the retained recovery copy at '" + Path.GetFileName(recoveryCopyPath) + "' while resolving the schema. " +
                ProjectInitializationRecovery.RestoreStep(Path.GetFileName(projectPath), Path.GetFileName(recoveryCopyPath));
        var names = string.Join(", ", MotifIssueSchema.Fields.Select(field => field.Name));
        return state == MotifIssueSchemaState.Ambiguous
            ? Refused(RefusalCodes.InitializationIssueSchemaAmbiguous, FailureReason.Refused,
                "The project defines one of " + names + " more than once. Resolve this schema conflict in FieldWorks " +
                "before rerunning project initialization." + recoveryMessage,
                ("fwDataPath", projectPath), ("recoveryCopyPath", recoveryCopyPath))
            : Refused(RefusalCodes.InitializationIssueSchemaIncompatible, FailureReason.Refused,
                "One of " + names + " is not a String on RnGenericRec with the analysis writing-system selector and no " +
                "destination or list, or the Motif issue record type's reserved id is used by another item. " +
                "Resolve it deliberately in FieldWorks before rerunning project initialization." + recoveryMessage,
                ("fwDataPath", projectPath), ("recoveryCopyPath", recoveryCopyPath));
    }

    private static CommandOutcome<ProjectInitializationResponse> UnknownOutcome(
        string projectPath, string recoveryCopyPath, string explanation, string? exception = null) =>
        Refused("initialization.outcome-unknown", FailureReason.StoreInconsistent,
            explanation.Trim() + " Do not retry or restore automatically. Inspect the saved project and recovery copy at '" +
            Path.GetFileName(recoveryCopyPath) + "' first. " +
            ProjectInitializationRecovery.RestoreStep(Path.GetFileName(projectPath), Path.GetFileName(recoveryCopyPath)),
            ("fwDataPath", projectPath), ("recoveryCopyPath", recoveryCopyPath), ("exceptionDetail", exception));

    private static bool DeleteVerifiedRecoveryCopy(string recoveryCopyPath)
    {
        try
        {
            ProjectInitializationRecovery.DeleteVerifiedCopy(recoveryCopyPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ExistingRecoveryPath(string recoveryCopyPath) =>
        File.Exists(recoveryCopyPath) ? recoveryCopyPath : null;

    private static CommandOutcome<ProjectInitializationResponse> Refused(
        string code,
        FailureReason reason,
        string message,
        params (string Key, string? Value)[] facts)
    {
        var factMap = facts.Where(fact => fact.Value is not null)
            .ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal);
        return CommandOutcome<ProjectInitializationResponse>.Refused(new Refusal(code, reason, message, factMap));
    }
}
