using System.Text.Json;
using SIL.Motif.Contract.Baselines;
using SIL.LCModel;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Retirement;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Queues a Baseline measure and reads its stored Parsimony Report.</summary>
public static class ParsimonyCommands
{
    static ParsimonyCommands() => OperationRegistryBootstrap.Initialize();

    /// <summary>The exact text required before a reviewed negative is staged in a Draft.</summary>
    public const string ReviewedNegativeConfirmationPhrase =
        "I confirm this form or reading is forbidden in the stated context.";

    /// <summary>The exact text required before a reviewed negative can be withdrawn.</summary>
    public const string ReviewedNegativeRetractionConfirmationPhrase =
        "I confirm this reviewed negative should be withdrawn.";

    /// <summary>Reads the current retirement Draft's Dry Run and any stored paired evidence.</summary>
    public static CommandOutcome<RetirementReviewQueryResponse> ReadRetirementReview(
        ReadRetirementReviewRequest request) => RetirementProposalReviewQuery.Read(request);

    /// <summary>
    /// Queues the requested fixed measure. A Grammar-group measure, or <c>all</c>, captures a Baseline first when
    /// none is current; an existing Baseline is never refreshed.
    /// </summary>
    /// <param name="request">The measure to queue.</param>
    /// <param name="parserPath">The parser the woken runner will use, recorded on the job; null records none.</param>
    public static CommandOutcome<JobEnqueuedResponse> Enqueue(EnqueueParsimonyReportRequest request,
        string? parserPath = null) =>
        Enqueue(request, MeasureRunner.Supports, parserPath);

    internal static CommandOutcome<JobEnqueuedResponse> Enqueue(
        EnqueueParsimonyReportRequest request, Func<string, bool> supportsMeasure, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(supportsMeasure);
        var admission = ParsimonyAdmission.CheckReport(request.MeasureId, request.EvidenceScope,
            request.AssessmentIds, supportsMeasure);
        if (admission is not null) return CommandOutcome<JobEnqueuedResponse>.Refused(admission);
        var assessmentIds = request.AssessmentIds ?? [];
        var needsGrammarBaseline = assessmentIds.Count == 0 &&
            (request.MeasureId == ParsimonyAdmission.AllMeasures ||
             MeasureCatalog.Find(request.MeasureId)?.Group == ParsimonyMeasureGroup.Grammar);
        if (needsGrammarBaseline && EnsureBaseline(request.FwDataPath, request.ProductVersion) is { } baselineRefusal)
            return CommandOutcome<JobEnqueuedResponse>.Refused(baselineRefusal);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var scopeBinding = new ParsimonyScopeBinding(request.EvidenceScope, null);
            var current = new BaselineRepository(database).GetCurrentEvidence(workspaceKey);
            if (assessmentIds.Count > 0)
            {
                if (current is null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.AssessmentBaselineMismatch, FailureReason.Refused,
                        "Parser Assessments require the exact current Baseline they measured."));
                var sourceDigest = BatchInvocationEvidence.DigestSource(current.Baseline.FwDataPath);
                var invalid = ValidateAssessmentReferences(database, assessmentIds, current.Baseline.Token,
                    sourceDigest, proposalId: null, proposalIntentDigest: null);
                if (invalid is not null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.InvalidAssessment, FailureReason.Refused, invalid));
            }
            var saved = new NamedSelectionRepository(database).GetDefault();
            if (current is not null && saved is not null)
            {
                var resolved = CurrentEvidenceQuery.ResolveSelection(current.Summary, saved);
                if (!resolved.Succeeded)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(resolved.Refusal!);
                var selection = resolved.Value!.Selection;
                scopeBinding = scopeBinding with
                {
                    Selection = new ParsimonySelectionSnapshot(selection.Name, resolved.Value!.ChosenTextIds,
                        saved.AddedWords, selection.Words, selection.Sha256),
                };
            }
            var jobId = CanonicalId.Mint("job/").Value;
            var input = JsonSerializer.Serialize(new ParsimonyJobInput(request.MeasureId, scopeBinding, assessmentIds),
                MotifJson.CreateOptions());
            var job = new JobRepository(database).CreateWithAssessments(jobId, workspaceKey,
                SIL.Motif.Worker.Parsimony.ParsimonyJobHandler.JobKind, JobParserPin.Stamp(input, parserPath),
                DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), assessmentIds);
            return CommandOutcome<JobEnqueuedResponse>.Success(
                new JobEnqueuedResponse(job.JobId, job.Kind, workspaceKey));
        });
    }

    /// <summary>Captures a Baseline when none is current; returns the refusal, or null on success.</summary>
    private static Refusal? EnsureBaseline(string fwDataPath, string productVersion)
    {
        var hasBaseline = ProjectStoreCommand.Run(fwDataPath, productVersion, (database, project) =>
            CommandOutcome<GroupStartState>.Success(new GroupStartState(
                new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project)) is not null,
                false)));
        if (!hasBaseline.Succeeded) return hasBaseline.Refusal;
        if (hasBaseline.Value!.HasBaseline) return null;
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath));
        return captured.Succeeded ? null : captured.Refusal;
    }

    private sealed record GroupStartState(bool HasBaseline, bool HasSelection);

    private static readonly Refusal NoParsimonySelectionRefusal = new(
        ParsimonyRefusalCodes.ParsimonySelectionNotConfigured, FailureReason.Refused,
        "No Parsimony Selection is saved. Choose Texts with `motif selection set-parsimony " +
        "--project <fwdata> --name <name> --texts <guid,...>`; the set is reused on every run.");

    /// <summary>The sentence shown once when the Text group was left out of an all-groups run.</summary>
    public const string TextGroupSkippedNote =
        "The Text group was not run: no Parsimony Selection is saved. Choose Texts with " +
        "`motif selection set-parsimony --project <fwdata> --name <name> --texts <guid,...>`, then run " +
        "`motif parsimony --group all` again; the saved set is reused on every run.";

    /// <summary>
    /// Queues one Parsimony group over the current Baseline, capturing a Baseline first when none is current.
    /// The Grammar group never reads Texts; the Text group reads the saved Parsimony Selection.
    /// </summary>
    /// <param name="request">The group, and optionally one measure of it, to queue.</param>
    /// <param name="parserPath">The parser the woken runner will use, recorded on the job; null records none.</param>
    public static CommandOutcome<JobEnqueuedResponse> EnqueueGroup(EnqueueParsimonyGroupRequest request,
        string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ParsimonyGroupRequests.TryParse(request.Group, out var group))
            return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(ParsimonyRefusalCodes.InvalidGroup,
                FailureReason.InvalidArgument, "Group must be 'grammar', 'text' or 'all'."));
        var refusal = ParsimonyAdmission.ResolveGroup(group, request.MeasureId, out var ids) ??
            ParsimonyAdmission.CheckAssessmentIds(request.AssessmentIds);
        if (refusal is not null) return CommandOutcome<JobEnqueuedResponse>.Refused(refusal);
        var assessmentIds = request.AssessmentIds ?? [];
        var needsTexts = ids.Any(id => MeasureCatalog.Find(id)!.Group == ParsimonyMeasureGroup.Text);

        var wholeGroup = group == ParsimonyGroupRequest.All &&
            (request.MeasureId is null || request.MeasureId == ParsimonyAdmission.AllMeasures);
        var state = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            CommandOutcome<GroupStartState>.Success(new GroupStartState(
                new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project)) is not null,
                new NamedSelectionRepository(database).GetParsimony() is not null)));
        if (!state.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(state.Refusal!);
        // A refusal must leave the project untouched, so it comes before any Baseline is captured.
        if (needsTexts && !state.Value!.HasSelection && !wholeGroup)
            return CommandOutcome<JobEnqueuedResponse>.Refused(NoParsimonySelectionRefusal);
        if (!state.Value!.HasBaseline)
        {
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(request.FwDataPath));
            if (!captured.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(captured.Refusal!);
        }

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var current = new BaselineRepository(database).GetCurrentEvidence(workspaceKey);
            if (current is null)
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                    RefusalCodes.BaselineMissing, FailureReason.NotFound,
                    SIL.Motif.Commands.Queries.BaselineAdvice.Missing("No Baseline is recorded.", project.FullFwDataPath)));
            if (assessmentIds.Count > 0)
            {
                var invalid = ValidateAssessmentReferences(database, assessmentIds, current.Baseline.Token,
                    BatchInvocationEvidence.DigestSource(current.Baseline.FwDataPath), proposalId: null,
                    proposalIntentDigest: null);
                if (invalid is not null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.InvalidAssessment, FailureReason.Refused, invalid));
            }
            var scope = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null);
            string? note = null;
            if (needsTexts)
            {
                var saved = new NamedSelectionRepository(database).GetParsimony();
                if (saved is null && wholeGroup)
                {
                    ids = ParsimonyAdmission.MeasureIdsFor(ParsimonyGroupRequest.Grammar);
                    note = TextGroupSkippedNote;
                }
                else if (saved is null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(NoParsimonySelectionRefusal);
                else
                {
                    var resolved = CurrentEvidenceQuery.ResolveSelection(current.Summary, saved);
                    if (!resolved.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(resolved.Refusal!);
                    var selection = resolved.Value!.Selection;
                    scope = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ParsimonySelection,
                        new ParsimonySelectionSnapshot(selection.Name, resolved.Value!.ChosenTextIds, saved.AddedWords,
                            selection.Words, selection.Sha256));
                }
            }
            var jobId = CanonicalId.Mint("job/").Value;
            var input = JsonSerializer.Serialize(new ParsimonyJobInput(
                ids.Count == 1 ? ids[0] : ParsimonyAdmission.AllMeasures, scope, assessmentIds, ids, note),
                MotifJson.CreateOptions());
            var job = new JobRepository(database).CreateWithAssessments(jobId, workspaceKey,
                SIL.Motif.Worker.Parsimony.ParsimonyJobHandler.JobKind, JobParserPin.Stamp(input, parserPath),
                DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), assessmentIds);
            return CommandOutcome<JobEnqueuedResponse>.Success(
                new JobEnqueuedResponse(job.JobId, job.Kind, workspaceKey, note));
        });
    }

    /// <summary>Queues candidate evidence for the exact completed Dry Run named by the request.</summary>
    /// <param name="request">The candidate evidence to queue.</param>
    /// <param name="parserPath">The parser the woken runner will use, recorded on the job; null records none.</param>
    public static CommandOutcome<JobEnqueuedResponse> EnqueueCandidate(EnqueueParsimonyCandidateRequest request,
        string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var admission = ParsimonyAdmission.Check(request.MeasureId, request.EvidenceScope, request.AssessmentIds) ??
            ParsimonyAdmission.CheckDryRunJobId(request.DryRunJobId);
        if (admission is not null) return CommandOutcome<JobEnqueuedResponse>.Refused(admission);
        var assessmentIds = request.AssessmentIds ?? [];

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            DryRunJobInput dryRunInput;
            DryRunSourceBinding sourceBinding;
            ParsimonyCandidateSource? candidateSource;
            try
            {
                candidateSource = ParsimonyCandidateSource.Read(database, request.DryRunJobId);
                if (candidateSource is null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.DryRunRequired, FailureReason.Refused,
                        ParsimonyAdmission.DryRunRequiredMessage));
                dryRunInput = candidateSource.DryRunInput;
                sourceBinding = candidateSource.Source;
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.DryRunEvidenceMissing, FailureReason.Refused,
                    "This Dry Run lacks frozen source or prerequisite evidence. Rerun its Dry Run."));
            }
            var dryRun = candidateSource.Job;
            if (assessmentIds.Count > 0)
            {
                var invalid = ValidateAssessmentReferences(database, assessmentIds, sourceBinding.Token,
                    sourceSha256: null, dryRunInput.Proposal.ProposalId,
                    dryRunInput.Proposal.IntentDigest);
                if (invalid is not null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.InvalidAssessment, FailureReason.Refused, invalid));
            }
            ParsimonyScopeBinding scopeBinding;
            if (request.EvidenceScope == ParsimonyEvidenceScopeKind.ProjectApproved)
            {
                scopeBinding = new ParsimonyScopeBinding(ParsimonyEvidenceScopeKind.ProjectApproved, null);
            }
            else
            {
                var current = new BaselineRepository(database).GetCurrentEvidence(dryRun.ProjectKey);
                if (current is null || current.Baseline.Token != sourceBinding.Token)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.SelectionUnavailable, FailureReason.Refused,
                        "The original Baseline's Default Selection is no longer available. Use 'project-approved' " +
                        "scope or rerun the Dry Run against the current Baseline."));
                var saved = new NamedSelectionRepository(database).GetDefault();
                if (saved is null)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        ParsimonyRefusalCodes.SelectionUnavailable, FailureReason.Refused,
                        "No Default Selection is saved for this project."));
                var resolved = CurrentEvidenceQuery.ResolveSelection(current.Summary, saved);
                if (!resolved.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(resolved.Refusal!);
                var selection = resolved.Value!.Selection;
                scopeBinding = new ParsimonyScopeBinding(request.EvidenceScope,
                    new ParsimonySelectionSnapshot(selection.Name, resolved.Value!.ChosenTextIds, saved.AddedWords,
                        selection.Words, selection.Sha256));
            }

            RetirementExpectationTranslation? retirementTranslation;
            try
            {
                retirementTranslation = CaptureRetirementTranslation(database, dryRunInput, sourceBinding,
                    scopeBinding, dryRun.DryRunJson);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                               InvalidDataException or JsonException or FormatException or
                                               IOException or NotSupportedException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.RetirementExpectationsUnavailable, FailureReason.Refused,
                    "Frozen retirement expectations could not be captured from the Dry Run source: " +
                    exception.Message));
            }

            var input = new ParsimonyCandidateJobInput(ParsimonyCandidateJobInput.CurrentSchemaVersion,
                dryRun.JobId, request.MeasureId, scopeBinding, assessmentIds, retirementTranslation);
            var jobId = CanonicalId.Mint("job/").Value;
            var json = JsonSerializer.Serialize(input, MotifJson.CreateOptions());
            var created = new JobRepository(database).CreateWithAssessments(jobId, dryRun.ProjectKey,
                ParsimonyCandidateEvidenceBuilder.JobKind, JobParserPin.Stamp(json, parserPath),
                DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), assessmentIds);
            return CommandOutcome<JobEnqueuedResponse>.Success(
                new JobEnqueuedResponse(created.JobId, created.Kind, created.ProjectKey));
        });
    }

    private static RetirementExpectationTranslation? CaptureRetirementTranslation(MotifDatabase database,
        DryRunJobInput dryRunInput, DryRunSourceBinding sourceBinding, ParsimonyScopeBinding scopeBinding,
        string? publishedDryRunJson)
    {
        var proposalId = CanonicalId.Parse(dryRunInput.Proposal.ProposalId);
        var draftRecord = new ProposalRepository(database).ListDrafts()
            .SingleOrDefault(item => item.ProposalId == proposalId);
        if (draftRecord?.ProposalJson is not { } draftJson) return null;
        var draft = JsonSerializer.Deserialize<DraftDocument>(draftJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("The retirement Draft is empty.");
        var proposal = dryRunInput.Proposal.Validate();
        var retirement = RetirementReviewEvidenceCapture.FindRetirementComposition(draft, proposal);
        if (retirement is null) return null;
        if (publishedDryRunJson is null)
            throw new InvalidDataException("The completed retirement Dry Run has no published effects.");

        using var source = BaselineReadCache.Open(sourceBinding.FwDataPath);
        return RetirementReviewEvidenceCapture.CaptureTranslation(draftJson, proposal, sourceBinding.Token,
            source.Cache, JobCommands.ParsePublishedDryRun(publishedDryRunJson), scopeBinding);
    }

    private static string? ValidateAssessmentReferences(MotifDatabase database,
        IReadOnlyList<string> assessmentIds, BaselineToken baselineToken, string? sourceSha256,
        string? proposalId, string? proposalIntentDigest)
    {
        var repository = new AssessmentRepository(database);
        foreach (var assessmentId in assessmentIds)
        {
            AssessmentRecord assessment;
            try
            {
                assessment = repository.Get(assessmentId);
            }
            catch (KeyNotFoundException)
            {
                return $"Parser Assessment '{assessmentId}' was not found.";
            }
            BaselineToken? recordedToken;
            try
            {
                recordedToken = JsonSerializer.Deserialize<BaselineToken>(assessment.BaselineToken,
                    MotifJson.CreateOptions());
            }
            catch (JsonException)
            {
                return $"Parser Assessment '{assessmentId}' has an invalid Baseline binding.";
            }
            var invocation = assessment.Invocation;
            if (recordedToken != baselineToken || assessment.Assessor != "pangloss" ||
                assessment.Kind != AssessmentKinds.ParseTime || assessment.ProposalId?.Value != proposalId ||
                assessment.ProposalIntentDigest != proposalIntentDigest || invocation is null ||
                assessment.GrammarSourceSha256 != invocation.SourceBytesSha256 || invocation.Threads < 1)
                return $"Parser Assessment '{assessmentId}' does not match the exact Baseline or Proposal.";
            if (sourceSha256 is not null && invocation.SourceBytesSha256 != sourceSha256)
                return $"Parser Assessment '{assessmentId}' was measured against different .fwdata bytes.";
        }
        return null;
    }

    /// <summary>Waits for candidate evidence and returns the stored before and after Reports.</summary>
    public static CommandOutcome<ParsimonyCandidateEvidenceResponse> WaitCandidate(
        WaitForParsimonyCandidateRequest request) => WaitCandidate(request, CancellationToken.None);

    /// <summary>Waits for candidate evidence; cancelling the token cancels the job and ends the wait.</summary>
    public static CommandOutcome<ParsimonyCandidateEvidenceResponse> WaitCandidate(
        WaitForParsimonyCandidateRequest request, CancellationToken cancellation, Action? wakeRunner = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var waited = JobWait.WaitAsync(request.FwDataPath, request.JobId, null, cancellation,
            request.Timeout, request.ProductVersion, wakeRunner: wakeRunner).GetAwaiter().GetResult();
        if (!waited.Succeeded) return CommandOutcome<ParsimonyCandidateEvidenceResponse>.Refused(waited.Refusal!);
        if (waited.Value!.Status != JobStatus.Completed)
        {
            var detail = ProjectStoreCommand.ReadExisting(request.FwDataPath,
                CommandOutcome<string>.Success("The candidate Parsimony job did not complete."),
                (database, _) =>
                CommandOutcome<string>.Success(ReadJobFailure(database, request.JobId)));
            return CommandOutcome<ParsimonyCandidateEvidenceResponse>.Refused(new Refusal(
                ParsimonyRefusalCodes.CandidateFailed, FailureReason.Refused,
                detail.Succeeded ? detail.Value! : "The candidate Parsimony job did not complete."));
        }

        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ParsimonyCandidateEvidenceResponse>.Refused(new Refusal(ParsimonyRefusalCodes.CandidateResultMissing, FailureReason.StoreInconsistent, "The completed candidate job has no stored evidence response.")),
            (database, _) =>
        {
            var resultJson = new JobRepository(database).Get(request.JobId)?.ResultJson;
            if (resultJson is null)
                return CommandOutcome<ParsimonyCandidateEvidenceResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.CandidateResultMissing, FailureReason.StoreInconsistent,
                    "The completed candidate job has no stored evidence response."));
            try
            {
                var response = JsonSerializer.Deserialize<ParsimonyCandidateEvidenceResponse>(resultJson,
                    MotifJson.CreateOptions());
                if (response is null || response.SchemaVersion != 1 || response.Candidate.DryRunJobId.Length == 0)
                    throw new JsonException("The candidate response shape is incomplete.");
                return CommandOutcome<ParsimonyCandidateEvidenceResponse>.Success(response);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
            {
                return CommandOutcome<ParsimonyCandidateEvidenceResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.CandidateResultInvalid, FailureReason.StoreInconsistent,
                    "The stored candidate evidence response is malformed."));
            }
        });
    }

    /// <summary>Waits for one report job and returns the report recorded by that job.</summary>
    public static CommandOutcome<ParsimonyReportResponse> Wait(WaitForParsimonyReportRequest request) =>
        Wait(request, CancellationToken.None);

    /// <summary>Waits for one report job; cancelling the token cancels the job and ends the wait.</summary>
    public static CommandOutcome<ParsimonyReportResponse> Wait(WaitForParsimonyReportRequest request,
        CancellationToken cancellation, Action? wakeRunner = null) =>
        WaitAsync(request, cancellation, wakeRunner).GetAwaiter().GetResult();

    /// <summary>Waits for one report job without holding a thread; cancelling the token cancels the job.</summary>
    public static async Task<CommandOutcome<ParsimonyReportResponse>> WaitAsync(
        WaitForParsimonyReportRequest request, CancellationToken cancellation, Action? wakeRunner = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var waited = await JobWait.WaitAsync(request.FwDataPath, request.JobId, null, cancellation,
            request.Timeout, request.ProductVersion, wakeRunner: wakeRunner).ConfigureAwait(false);
        if (!waited.Succeeded) return CommandOutcome<ParsimonyReportResponse>.Refused(waited.Refusal!);
        if (waited.Value!.Status != JobStatus.Completed)
            return CommandOutcome<ParsimonyReportResponse>.Refused(JobFailed(request.FwDataPath,
                request.ProductVersion, request.JobId, waited.Value));

        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(ParsimonyRefusalCodes.ResultMissing, FailureReason.StoreInconsistent, "The completed Parsimony job has no stored Report identity.")),
            (database, _) =>
        {
            var identity = ReadResultIdentity(database, request.JobId);
            if (identity.Refusal is not null) return CommandOutcome<ParsimonyReportResponse>.Refused(identity.Refusal);
            if (identity.ReportIds.Count != 1)
                return CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.ResultInvalid, FailureReason.Refused,
                    $"Parsimony job '{request.JobId}' ran several measures; read its Reports as a set."));
            return ReadReport(database, identity.ReportIds[0]);
        });
    }

    /// <summary>Waits for an all-measures job and returns the Report it stored for each measure.</summary>
    public static CommandOutcome<ParsimonyReportSetResponse> WaitAll(WaitForParsimonyReportSetRequest request,
        CancellationToken cancellation = default, Action? wakeRunner = null) =>
        WaitAllAsync(request, cancellation, wakeRunner).GetAwaiter().GetResult();

    /// <summary>As <see cref="WaitAll"/> without holding a thread while the job runs.</summary>
    public static async Task<CommandOutcome<ParsimonyReportSetResponse>> WaitAllAsync(
        WaitForParsimonyReportSetRequest request, CancellationToken cancellation, Action? wakeRunner = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var waited = await JobWait.WaitAsync(request.FwDataPath, request.JobId, null, cancellation,
            request.Timeout, request.ProductVersion, wakeRunner: wakeRunner).ConfigureAwait(false);
        if (!waited.Succeeded) return CommandOutcome<ParsimonyReportSetResponse>.Refused(waited.Refusal!);
        if (waited.Value!.Status != JobStatus.Completed)
            return CommandOutcome<ParsimonyReportSetResponse>.Refused(JobFailed(request.FwDataPath,
                request.ProductVersion, request.JobId, waited.Value));

        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ParsimonyReportSetResponse>.Refused(new Refusal(ParsimonyRefusalCodes.ResultMissing, FailureReason.StoreInconsistent, "The completed Parsimony job has no stored Report identity.")),
            (database, _) =>
        {
            var identity = ReadResultIdentity(database, request.JobId);
            if (identity.Refusal is not null) return CommandOutcome<ParsimonyReportSetResponse>.Refused(identity.Refusal);
            var reports = new List<ParsimonyReportResponse>();
            foreach (var reportId in identity.ReportIds)
            {
                var stored = ReadReport(database, reportId);
                if (!stored.Succeeded) return CommandOutcome<ParsimonyReportSetResponse>.Refused(stored.Refusal!);
                reports.Add(stored.Value!);
            }
            return CommandOutcome<ParsimonyReportSetResponse>.Success(new ParsimonyReportSetResponse(
                request.JobId, reports[0].Inputs.BundleId, reports, ReadJobNote(database, request.JobId)));
        });
    }

    // The note the group enqueue stored on the job, so a later wait shows it too.
    private static string? ReadJobNote(MotifDatabase database, string jobId)
    {
        var input = new JobRepository(database).Get(jobId)?.InputJson;
        if (input is null) return null;
        try
        {
            using var document = JsonDocument.Parse(input);
            return document.RootElement.TryGetProperty("note", out var note) && note.ValueKind == JsonValueKind.String
                ? note.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Refusal JobFailed(string fwDataPath, string productVersion, string jobId, JobStatusResponse job)
    {
        var detail = ProjectStoreCommand.ReadExisting(fwDataPath,
            CommandOutcome<string>.Success($"Parsimony job '{jobId}' was not found."),
            (database, _) =>
            CommandOutcome<string>.Success(ReadJobFailure(database, jobId)));
        var message = detail.Succeeded ? detail.Value! :
            $"Parsimony job '{jobId}' finished as {JobStatusJson.ToWire(job.Status!.Value)}.";
        return new Refusal(ParsimonyRefusalCodes.JobFailed, FailureReason.Refused, message);
    }

    // Reads the Report ids a completed job recorded in its result.
    private static (IReadOnlyList<string> ReportIds, Refusal? Refusal) ReadResultIdentity(MotifDatabase database,
        string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        if (job?.ResultJson is null)
            return ([], new Refusal(ParsimonyRefusalCodes.ResultMissing, FailureReason.StoreInconsistent,
                "The completed Parsimony job has no stored Report identity."));
        try
        {
            using var result = JsonDocument.Parse(job.ResultJson);
            var ids = result.RootElement.GetProperty("reportIds").EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty).ToArray();
            if (ids.Length == 0 || ids.Any(string.IsNullOrEmpty)) throw new InvalidOperationException();
            return (ids, null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
                                           KeyNotFoundException)
        {
            return ([], new Refusal(ParsimonyRefusalCodes.ResultInvalid, FailureReason.StoreInconsistent,
                "The completed Parsimony job has a malformed Report identity."));
        }
    }

    /// <summary>
    /// Reads a stored Parsimony Report without invoking PanGloss: whole when it fits the read budget, to the file <c>out</c> names with a
    /// header answer, and otherwise refused with the flag that writes it.
    /// </summary>
    public static CommandOutcome<ParsimonyReportResponse> Show(ShowParsimonyReportRequest request)
    {
        var whole = ShowWhole(request);
        if (!whole.Succeeded) return whole;
        var report = whole.Value!;
        if (request.Out is not null)
        {
            var written = ReadFile.WriteWhole(request.Out, request.Force, report, report.Findings.Count);
            return written.Refusal is not null ? CommandOutcome<ParsimonyReportResponse>.Refused(written.Refusal)
                : CommandOutcome<ParsimonyReportResponse>.Success(report with
                {
                    Findings = [], Text = "", MeasureRuns = [], DispositionProjection = null, Notes = [], Out = written.Receipt,
                });
        }
        var bytes = ReadBudget.EmittedBytes(report);
        return bytes <= ReadBudget.Bytes ? whole : CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(
            ParsimonyRefusalCodes.ShowReportOverBudget, FailureReason.Refused,
            $"Report {report.ReportId} holds {report.Findings.Count} findings and takes {bytes} bytes, over the {ReadBudget.Bytes}-byte " +
            "read budget. Write it to a file with --out <file>, or read its rows a page at a time with parsimony view.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["reportId"] = report.ReportId, ["bytes"] = bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["budgetBytes"] = ReadBudget.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["findings"] = report.Findings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
    }

    /// <summary>Reads a stored Parsimony Report whole, for the window, which draws all of it.</summary>
    public static CommandOutcome<ParsimonyReportResponse> ShowWhole(ShowParsimonyReportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ReportId))
            return CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(
                ParsimonyRefusalCodes.ReportIdRequired, FailureReason.InvalidArgument,
                "A Report id is required."));
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(ParsimonyRefusalCodes.ReportNotFound, FailureReason.NotFound, $"Parsimony Report '{request.ReportId}' was not found.")),
            (database, _) => ReadReport(database, request.ReportId));
    }

    /// <summary>Names the newest stored Parsimony Report and its bundle, reading the store only and never a parser.</summary>
    public static CommandOutcome<ParsimonyLatestReportResponse> ReadLatest(ReadLatestParsimonyReportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FwDataPath) || string.IsNullOrWhiteSpace(request.ProductVersion))
            return Refused<ParsimonyLatestReportResponse>(ParsimonyRefusalCodes.InvalidLatestRequest, FailureReason.InvalidArgument,
                "A FieldWorks project path and a Motif product version are required.");
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ParsimonyLatestReportResponse>.Refused(new Refusal(ParsimonyRefusalCodes.NoReport, FailureReason.NotFound, "No Parsimony Report yet.")),
            (database, _) =>
        {
            var latest = new ReportRepository(database).GetLatest("parsimony");
            if (latest is null)
                return Refused<ParsimonyLatestReportResponse>(ParsimonyRefusalCodes.NoReport, FailureReason.NotFound,
                    "No Parsimony Report yet.");
            var stored = ReadReport(latest);
            if (!stored.Succeeded) return CommandOutcome<ParsimonyLatestReportResponse>.Refused(stored.Refusal!);
            return CommandOutcome<ParsimonyLatestReportResponse>.Success(
                new ParsimonyLatestReportResponse(stored.Value!.ReportId, stored.Value.Inputs.BundleId));
        });
    }

    internal const string ReportBaselineMismatch =
        "The Report was measured from a different Baseline. Run the measure again against the current Baseline.";

    /// <summary>Composes a disposition from one exact finding in the current project's stored Report.</summary>
    public static CommandOutcome<ComposedOperationsResponse> RecordDisposition(
        RecordParsimonyDispositionFromFindingRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ReportId) || string.IsNullOrWhiteSpace(request.FindingId) ||
            string.IsNullOrWhiteSpace(request.Disposition) || string.IsNullOrWhiteSpace(request.RecordTypeId) ||
            string.IsNullOrWhiteSpace(request.DraftName))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.DispositionRequestInvalid,
                FailureReason.InvalidArgument, "A Report, finding, disposition, Notebook record type, and Draft are required.");
        if (!CanonicalId.TryParse(request.RecordTypeId, out _))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.RecordTypeIdInvalid,
                FailureReason.InvalidArgument, "--record-type must be the portable ID shown by parsimony record-types.");
        if (string.IsNullOrWhiteSpace(request.ProductVersion))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.DispositionRequestInvalid,
                FailureReason.InvalidArgument, "A Motif product version is required.");

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var stored = ReadReport(database, request.ReportId);
            if (!stored.Succeeded) return CommandOutcome<ComposedOperationsResponse>.Refused(stored.Refusal!);

            var report = stored.Value ?? throw new InvalidDataException("A successful report read returned no report.");
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var baselines = new BaselineRepository(database);
            var current = baselines.GetCurrentPublished(workspaceKey);
            var evidenceIsCurrent = current is not null && current.Token == report.Inputs.BaselineToken;
            // A Report measured just before an Apply may still confirm its decision was recorded; it stages nothing.
            var measuredBeforeApply = !evidenceIsCurrent &&
                baselines.GetLatestCaptured(workspaceKey)?.Token == report.Inputs.BaselineToken;
            if (!evidenceIsCurrent && !measuredBeforeApply)
                return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.ReportBaselineMismatch,
                    FailureReason.Refused, ReportBaselineMismatch);

            var matches = report.Findings.Where(item =>
                string.Equals(item.FindingId, request.FindingId, StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0)
                return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.FindingNotInReport,
                    FailureReason.NotFound,
                    $"Finding '{request.FindingId}' is not in Parsimony Report '{request.ReportId}'.");
            if (matches.Length > 1)
                return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.FindingAmbiguous,
                    FailureReason.Refused,
                    $"Finding '{request.FindingId}' matches {matches.Length} findings in Parsimony Report " +
                    $"'{request.ReportId}', so no single finding can be disposed.");
            var finding = matches[0];

            return ProposalCommands.ComposeRecordParsimonyDispositionFromFinding(
                database, project, request, report, finding, evidenceIsCurrent);
        });
    }

    /// <summary>Stages an agent-attributed revision of a saved disposition in a Draft Proposal.</summary>
    public static CommandOutcome<ComposedOperationsResponse> ReviseDisposition(
        ReviseParsimonyDispositionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FwDataPath) || string.IsNullOrWhiteSpace(request.ProductVersion) ||
            string.IsNullOrWhiteSpace(request.DraftName) || string.IsNullOrWhiteSpace(request.IntentJson))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.DispositionRevisionRequestInvalid,
                FailureReason.InvalidArgument, "A project, product version, Draft, and revision intent are required.");
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            ProposalCommands.ComposeReviseParsimonyDisposition(database, project, request.DraftName,
                request.IntentJson));
    }

    /// <summary>Stages an agent-attributed retraction of a saved disposition in a Draft Proposal.</summary>
    public static CommandOutcome<ComposedOperationsResponse> RetractDisposition(
        RetractParsimonyDispositionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FwDataPath) || string.IsNullOrWhiteSpace(request.ProductVersion) ||
            string.IsNullOrWhiteSpace(request.DraftName) || string.IsNullOrWhiteSpace(request.IntentJson))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.DispositionRetractionRequestInvalid,
                FailureReason.InvalidArgument, "A project, product version, Draft, and retraction intent are required.");
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            ProposalCommands.ComposeRetractParsimonyDisposition(database, project, request.DraftName,
                request.IntentJson));
    }

    /// <summary>Lists saved Notebook record types with their portable IDs for explicit selection.</summary>
    public static CommandOutcome<NotebookRecordTypesResponse> ListNotebookRecordTypes(
        ListNotebookRecordTypesRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FwDataPath))
            return Refused<NotebookRecordTypesResponse>("project.invalid", FailureReason.InvalidArgument,
                "A FieldWorks project path is required.");
        try
        {
            var project = ProjectStoreCommand.Locate(request.FwDataPath);
            var types = ProjectReadCache.ReadSaved(project, (_, cache) =>
            {
                var root = cache.LangProject.ResearchNotebookOA?.RecTypesOA;
                if (root is null) return Array.Empty<NotebookRecordType>();
                var result = new List<NotebookRecordType>();
                void AddChildren(IEnumerable<ICmPossibility> possibilities)
                {
                    foreach (var possibility in possibilities)
                    {
                        var name = WritingSystemTextReader.BestAnalysis(cache, possibility.Name).Text;
                        result.Add(new NotebookRecordType(CanonicalId.FromGuid(possibility.Guid).Value,
                            string.IsNullOrWhiteSpace(name) ? "(unnamed record type)" : name));
                        AddChildren(possibility.SubPossibilitiesOS.Cast<ICmPossibility>());
                    }
                }
                AddChildren(root.PossibilitiesOS.Cast<ICmPossibility>());
                return result.OrderBy(item => item.Name, StringComparer.Ordinal)
                    .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            });
            return CommandOutcome<NotebookRecordTypesResponse>.Success(new NotebookRecordTypesResponse(types));
        }
        catch (FileNotFoundException exception)
        {
            return Refused<NotebookRecordTypesResponse>("project.not-found", FailureReason.NotFound, exception.Message);
        }
        catch (ProjectSavingException)
        {
            return Refused<NotebookRecordTypesResponse>("project.saving", FailureReason.Busy,
                "FieldWorks is saving the project. Try again in a moment.");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
                                          InvalidDataException or LcmInitializationException)
        {
            return Refused<NotebookRecordTypesResponse>("project.unreadable", FailureReason.Refused,
                "Motif could not read the saved Notebook record types: " + exception.Message);
        }
    }

    /// <summary>Reads the saved, exact positive and negative expectation input from the project.</summary>
    public static CommandOutcome<ParsimonyExpectationProjection> ReadExpectations(
        ReadParsimonyExpectationsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FwDataPath))
            return Refused<ParsimonyExpectationProjection>("project.invalid", FailureReason.InvalidArgument,
                "A FieldWorks project path is required.");
        try
        {
            var project = ProjectStoreCommand.Locate(request.FwDataPath);
            var projection = ProjectReadCache.ReadSaved(project, (_, cache) =>
                ParsimonyExpectationProjectionBuilder.Build(cache));
            return ReadPaging.Page(projection, projection.RowTotal, request.Limit, request.Cursor, request.Out, request.Force,
                (all, offset, rows) => all.Window(offset, rows), (page, step) => page.WithNextStep(step),
                (page, receipt) => page with { Out = receipt }, request.NextStep);
        }
        catch (FileNotFoundException exception)
        {
            return Refused<ParsimonyExpectationProjection>("project.not-found", FailureReason.NotFound,
                exception.Message);
        }
        catch (ProjectSavingException)
        {
            return Refused<ParsimonyExpectationProjection>("project.saving", FailureReason.Busy,
                "FieldWorks is saving the project. Try again in a moment.");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
                                          InvalidDataException or LcmInitializationException)
        {
            return Refused<ParsimonyExpectationProjection>("project.unreadable", FailureReason.Refused,
                "Motif could not read the saved Parsimony expectations: " + exception.Message);
        }
    }

    /// <summary>Stages a human-confirmed surface or reading negative in the named Draft.</summary>
    public static CommandOutcome<ComposedOperationsResponse> ConfirmReviewedNegative(
        ConfirmReviewedNegativeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(request.Confirmation, ReviewedNegativeConfirmationPhrase, StringComparison.Ordinal))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.NegativeConfirmationRequired,
                FailureReason.InvalidArgument,
                "Confirm this reviewed negative with: " + ReviewedNegativeConfirmationPhrase);
        if (string.IsNullOrWhiteSpace(request.DraftName) || string.IsNullOrWhiteSpace(request.IntentJson) ||
            string.IsNullOrWhiteSpace(request.ProductVersion))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.NegativeRequestInvalid,
                FailureReason.InvalidArgument, "A Draft, reviewed-negative intent, and Motif product version are required.");
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            ProposalCommands.ComposeRecordReviewedNegative(database, project, request.DraftName, request.IntentJson));
    }

    /// <summary>Stages a human-confirmed withdrawal of an exact current reviewed-negative revision head.</summary>
    public static CommandOutcome<ComposedOperationsResponse> RetractReviewedNegative(
        RetractReviewedNegativeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(request.Confirmation, ReviewedNegativeRetractionConfirmationPhrase, StringComparison.Ordinal))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.NegativeConfirmationRequired,
                FailureReason.InvalidArgument,
                "Confirm this reviewed negative retraction with: " + ReviewedNegativeRetractionConfirmationPhrase);
        if (string.IsNullOrWhiteSpace(request.DraftName) || string.IsNullOrWhiteSpace(request.IntentJson) ||
            string.IsNullOrWhiteSpace(request.ProductVersion))
            return Refused<ComposedOperationsResponse>(ParsimonyRefusalCodes.NegativeRequestInvalid,
                FailureReason.InvalidArgument, "A Draft, retraction intent, and Motif product version are required.");
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            ProposalCommands.ComposeRetractReviewedNegative(database, project, request.DraftName, request.IntentJson));
    }

    private static CommandOutcome<ParsimonyReportResponse> ReadReport(MotifDatabase database, string reportId)
    {
        var report = new ReportRepository(database).Get(reportId);
        if (report is null || report.Kind != "parsimony")
            return CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(
                ParsimonyRefusalCodes.ReportNotFound, FailureReason.NotFound,
                $"Parsimony Report '{reportId}' was not found."));
        return ReadReport(report);
    }

    // Parses and checks one already-read row, so a caller that holds the row reads and parses it once.
    private static CommandOutcome<ParsimonyReportResponse> ReadReport(ReportRecord report)
    {
        var reportId = report.ReportId;
        try
        {
            var stored = JsonSerializer.Deserialize<ParsimonyReportResponse>(report.ReportJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (stored is null || stored.ReportId != report.ReportId || !IsComplete(stored) ||
                stored.JoinQuality is null ||
                !stored.AssessmentIds.SequenceEqual(stored.Inputs.AssessmentIds, StringComparer.Ordinal))
                throw new JsonException("The stored Parsimony Report shape is inconsistent.");
            return CommandOutcome<ParsimonyReportResponse>.Success(stored);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return CommandOutcome<ParsimonyReportResponse>.Refused(new Refusal(
                ParsimonyRefusalCodes.ReportDamaged, FailureReason.StoreInconsistent,
                $"Parsimony Report '{reportId}' is damaged: {exception.Message} {DamagedReportGuidance}"));
        }
    }

    /// <summary>
    /// What to do about a stored Report this version cannot read. A Report from an earlier version is refused
    /// rather than read through a compatibility path, and a fresh run of its measure writes a new one.
    /// </summary>
    internal const string DamagedReportGuidance = "Run the measure again for a new Report; this one cannot be read.";

    /// <summary>
    /// Whether a deserialized Report has every required member. JSON can hold an explicit null where the
    /// record expects a value, and such a Report is refused as damaged rather than read.
    /// </summary>
    internal static bool IsComplete(ParsimonyReportResponse report) =>
        report.ReportId is not null && report.Text is not null && report.Inputs is not null &&
        report.AssessmentIds is not null && report.Findings is not null && report.Notes is not null &&
        report.Notes.All(note => note is not null && note.Kind is not null && note.MeasureId is not null &&
            note.Text is not null) &&
        report.Findings.All(finding =>
            finding.FindingId is not null && finding.MeasureId is not null &&
            finding.AttachesTo is { Identity: not null } &&
            finding.Number is not null && finding.Threshold is not null && finding.EvidenceDigest is not null &&
            finding.EvidenceRefs is { } refs && refs.All(reference => reference is not null) &&
            finding.RecipeLink is not null && finding.Limitations is not null);

    private static string ReadJobFailure(MotifDatabase database, string jobId)
    {
        var resultJson = new JobRepository(database).Get(jobId)?.ResultJson;
        if (resultJson is null) return $"Parsimony job '{jobId}' did not complete.";
        try
        {
            using var result = JsonDocument.Parse(resultJson);
            if (result.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                return detail.GetString()!;
        }
        catch (JsonException) { }
        return $"Parsimony job '{jobId}' did not complete.";
    }

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message)
        where T : class => CommandOutcome<T>.Refused(new Refusal(code, reason, message));
}
