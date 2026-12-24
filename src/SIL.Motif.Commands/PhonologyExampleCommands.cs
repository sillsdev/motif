using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using System.Globalization;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Saves and reads cited phonology Example Set revisions in a project's Motif store.</summary>
public static class PhonologyExampleCommands
{
    /// <summary>Saves a new Example Set revision or advances the named set at its exact current revision.</summary>
    /// <param name="request">The project, immutable set content, and optional revision and Proposal bindings.</param>
    public static CommandOutcome<PhonologyExamplesSavedResponse> Save(SavePhonologyExamplesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatedPhonologyExamples validated;
        try
        {
            validated = PhonologyExampleValidation.ValidateAndCopy(request.Name, request.Examples,
                request.ExpectedRevisionId, request.ProposalId);
        }
        catch (ArgumentException exception)
        {
            return Invalid<PhonologyExamplesSavedResponse>(exception.Message);
        }

        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            try
            {
                var verification = "not-applicable";
                if (PhonologyEntryVerification.HasFieldWorksContext(validated.Examples))
                {
                    var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                    if (baseline is null) verification = "not-verified-no-baseline";
                    else if (!File.Exists(baseline.FwDataPath)) verification = "not-verified-baseline-file-missing";
                    else
                    {
                        PhonologyEntryVerification.Missing? missing = null;
                        try { missing = PhonologyEntryVerification.FindMissing(baseline.FwDataPath, validated.Examples); }
                        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                        {
                            verification = "not-verified-baseline-file-missing";
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                            System.Xml.XmlException)
                        {
                            return CommandOutcome<PhonologyExamplesSavedResponse>.Refused(UnreadBaseline(exception));
                        }
                        if (missing is { Total: > 0 })
                            return CommandOutcome<PhonologyExamplesSavedResponse>.Refused(new Refusal(
                                RefusalCodes.PhonologyExamplesEntryNotFound, FailureReason.NotFound,
                                $"{missing.Total} example(s) name FieldWorks entries or MSAs that are not in the current " +
                                "Baseline: " + string.Join("; ", missing.Lines) +
                                (missing.Total > missing.Lines.Count
                                    ? $"; and {missing.Total - missing.Lines.Count} more." : "."),
                                new Dictionary<string, string>
                                {
                                    ["missingExamples"] = missing.Total.ToString(CultureInfo.InvariantCulture),
                                }));
                        if (missing is not null) verification = "verified";
                    }
                }
                var saved = new PhonologyExampleSetRepository(database).Save(validated.Name,
                    validated.Examples, validated.ExpectedRevisionId, validated.ProposalId);
                return CommandOutcome<PhonologyExamplesSavedResponse>.Success(
                    new PhonologyExamplesSavedResponse(saved, verification));
            }
            catch (PhonologyExampleSetRevisionConflictException exception)
            {
                return CommandOutcome<PhonologyExamplesSavedResponse>.Refused(new Refusal(
                    "phonology-examples.revision-conflict", FailureReason.Refused, exception.Message));
            }
            catch (KeyNotFoundException exception)
            {
                return CommandOutcome<PhonologyExamplesSavedResponse>.Refused(new Refusal(
                    "phonology-examples.proposal-not-found", FailureReason.NotFound, exception.Message));
            }
            catch (ArgumentException exception)
            {
                return Invalid<PhonologyExamplesSavedResponse>(exception.Message);
            }
        });
    }

    // A Baseline that is there and cannot be read leaves the entries unchecked, so nothing is saved.
    private static Refusal UnreadBaseline(Exception exception) =>
        ProjectFileHeldException.IsSharingViolation(exception)
            ? new Refusal(RefusalCodes.ProjectStartupBusy, FailureReason.Busy,
                "Another Motif task is using the Baseline's project file. Nothing was saved. Wait for it to finish, " +
                "then try again.")
            : new Refusal(RefusalCodes.ProjectUnreadable, FailureReason.Refused,
                "Motif could not read the Baseline's project file, so the entries could not be checked. Nothing was " +
                "saved. Capture a new Baseline, then try again.");

    /// <summary>Lists current Example Set revisions for the project in stable identifier order.</summary>
    /// <param name="request">The project, bounded page size, and optional project-scoped cursor.</param>
    public static CommandOutcome<PhonologyExamplesListResponse> List(ListPhonologyExamplesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (PagingRefusal<PhonologySetListCursor>(request.Limit, request.Cursor, out var listCursor) is { } listRefusal)
            return CommandOutcome<PhonologyExamplesListResponse>.Refused(listRefusal);

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<PhonologyExamplesListResponse>.Success(new([], null)),
            (database, _) =>
        {
            try
            {
                return CommandOutcome<PhonologyExamplesListResponse>.Success(
                    new PhonologyExampleSetRepository(database).List(request.Limit, listCursor));
            }
            catch (ArgumentException exception)
            {
                return Invalid<PhonologyExamplesListResponse>(exception.Message);
            }
        });
    }

    /// <summary>Reads one immutable Example Set revision and a bounded page of its examples.</summary>
    /// <param name="request">The project, exact revision, page size, and optional revision-scoped cursor.</param>
    public static CommandOutcome<PhonologyExamplesPageResponse> Show(ShowPhonologyExamplesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            PhonologyExampleValidation.ValidateRevisionId(request.RevisionId);
        }
        catch (ArgumentException exception)
        {
            return Invalid<PhonologyExamplesPageResponse>(exception.Message);
        }
        if (PagingRefusal<PhonologyPageCursor>(request.Limit, request.Cursor, out var showCursor, request.RevisionId) is { } showRefusal)
            return CommandOutcome<PhonologyExamplesPageResponse>.Refused(showRefusal);

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<PhonologyExamplesPageResponse>.Refused(new Refusal("phonology-examples.revision-not-found", FailureReason.NotFound, $"Example Set revision '{request.RevisionId}' was not found.")),
            (database, _) =>
        {
            try
            {
                var page = new PhonologyExampleSetRepository(database).Read(request.RevisionId,
                    request.Limit, showCursor);
                return CommandOutcome<PhonologyExamplesPageResponse>.Success(page);
            }
            catch (KeyNotFoundException exception)
            {
                return CommandOutcome<PhonologyExamplesPageResponse>.Refused(new Refusal(
                    "phonology-examples.revision-not-found", FailureReason.NotFound, exception.Message));
            }
            catch (ArgumentException exception)
            {
                return Invalid<PhonologyExamplesPageResponse>(exception.Message);
            }
        });
    }

    /// <summary>Queues an advisory check of one saved revision against the current Baseline's grammar.</summary>
    /// <param name="request">The project, exact revision, optional Baseline binding and optional ceilings.</param>
    /// <param name="parserPath">The parser the woken runner will use, recorded on the job; null records none.</param>
    public static CommandOutcome<JobEnqueuedResponse> Check(PhonologyCheckRequest request, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var limits = request.Limits ?? PhonologyExampleValidation.DefaultLimits;
        try
        {
            PhonologyExampleValidation.ValidateRevisionId(request.RevisionId);
        }
        catch (ArgumentException exception)
        {
            return Invalid<JobEnqueuedResponse>(exception.Message);
        }
        if (!PhonologyExampleValidation.AreLimitsInRange(limits))
            return Invalid<JobEnqueuedResponse>("The work and time ceilings must be positive and at most " +
                $"{PhonologyExampleValidation.MaxWorkCap.ToString(CultureInfo.InvariantCulture)} and " +
                $"{PhonologyExampleValidation.MaxTimeoutMs.ToString(CultureInfo.InvariantCulture)} milliseconds.");

        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            try
            {
                new PhonologyExampleSetRepository(database).Read(request.RevisionId, 1, null);
            }
            catch (KeyNotFoundException exception)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                    "phonology-examples.revision-not-found", FailureReason.NotFound, exception.Message));
            }
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var current = new BaselineRepository(database).GetCurrentEvidence(workspaceKey);
            if (current is null)
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal("phonology-examples.no-baseline",
                    FailureReason.Refused, Queries.BaselineAdvice.Missing("No Baseline is recorded, so phonology examples cannot be checked.", project.FullFwDataPath)));
            if (request.Baseline is not null && request.Baseline != current.Baseline.Token)
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal("phonology-examples.baseline-changed",
                    FailureReason.Refused, "The named Baseline is no longer the current one; check against the current Baseline."));
            var jobId = CanonicalId.Mint("job/").Value;
            var input = JsonSerializer.Serialize(new PhonologyCheckJobInput(request.RevisionId,
                current.Baseline.Token, limits), MotifJson.CreateOptions());
            var job = new JobRepository(database).Create(jobId, workspaceKey, PhonologyCheckJobHandler.JobKind,
                JobParserPin.Stamp(input, parserPath),
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return CommandOutcome<JobEnqueuedResponse>.Success(
                new JobEnqueuedResponse(job.JobId, job.Kind, workspaceKey));
        });
    }

    private static Refusal? PagingRefusal<T>(int? limit, string? text, out T? cursor, string? ownerId = null) where T : class
    {
        cursor = null;
        if (limit is < 1 or > PhonologyExampleValidation.MaxPageSize)
            return new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"The limit must be from 1 to {PhonologyExampleValidation.MaxPageSize}.");
        if (!PhonologyCursorCodec.TryDecode(text, out cursor))
            return new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                "The cursor must be the nextCursor a previous page returned.");
        try
        {
            if (cursor is PhonologyPageCursor page && ownerId is not null) PhonologyExampleValidation.ValidatePageCursor(page, ownerId);
        }
        catch (ArgumentException exception)
        {
            return new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, exception.Message);
        }
        return null;
    }

    /// <summary>Reads the stored result of one phonology check as a summary page or one complete example.</summary>
    /// <param name="request">The project, the check's Assessment id, and the closed page or example selection.</param>
    public static CommandOutcome<PhonologyResultsResponse> Results(PhonologyResultsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Read is null)
            return Invalid<PhonologyResultsResponse>("A results request names a page or an example to read.");
        PhonologyPageCursor? resultsCursor = null;
        if (request.Read is PhonologyResultsRead.Page { Limit: var pageLimit, Cursor: var pageCursor } &&
            PagingRefusal(pageLimit, pageCursor, out resultsCursor, request.AssessmentId) is { } resultsRefusal)
            return CommandOutcome<PhonologyResultsResponse>.Refused(resultsRefusal);

        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<PhonologyResultsResponse>.Refused(new Refusal("phonology-examples.assessment-not-found", FailureReason.NotFound, $"Assessment '{request.AssessmentId}' was not found.")),
            (database, _) =>
        {
            var results = new PhonologyAssessmentRepository(database);
            try
            {
                PhonologyResultsResponse response = request.Read switch
                {
                    PhonologyResultsRead.Page page =>
                        results.ReadPage(request.AssessmentId, page.Limit, resultsCursor),
                    PhonologyResultsRead.Example example =>
                        results.ReadExample(request.AssessmentId, example.ExampleId),
                    _ => throw new ArgumentException("Unknown results selection."),
                };
                return CommandOutcome<PhonologyResultsResponse>.Success(response);
            }
            catch (KeyNotFoundException exception)
            {
                var code = exception is PhonologyExampleNotFoundException
                    ? "phonology-examples.example-not-found" : "phonology-examples.assessment-not-found";
                return CommandOutcome<PhonologyResultsResponse>.Refused(new Refusal(
                    code, FailureReason.NotFound, exception.Message));
            }
            catch (ArgumentException exception)
            {
                return Invalid<PhonologyResultsResponse>(exception.Message);
            }
        });
    }

    private static CommandOutcome<T> Invalid<T>(string message) where T : class? =>
        CommandOutcome<T>.Refused(new Refusal(
            "phonology-examples.invalid", FailureReason.InvalidArgument, message));
}
