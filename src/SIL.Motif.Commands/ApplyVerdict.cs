using SIL.LCModel;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// What <c>apply --proposal</c> would answer for one Proposal and actor now, asked without applying. It calls the
/// checks Apply calls, in Apply's order, on the store and a private copy of the saved project, and writes neither.
/// </summary>
/// <remarks>
/// Where the Guide holds an ambiguity pattern, or the Proposal touches one, it also runs the operations on that copy, so
/// the links Apply would strand are found. Without a pattern the operations are not run, and what only running them shows
/// (a removal the Dry Run did not list, effects that differ from it) is not checked. Nor is what only happens to a
/// running Apply: a lock or another Apply taken meanwhile, a failing save or store write. Pinned by
/// <c>ApplyVerdictAgreesWithApplyTests</c>.
/// </remarks>
internal static class ApplyVerdict
{
    /// <summary>The first refusal Apply would give, or why that could not be worked out; neither when it would go through.</summary>
    /// <param name="Refusal">Apply's first refusal.</param>
    /// <param name="Unknown">Why the answer is not known.</param>
    /// <param name="Status">The Proposal's stored status, when it could be read.</param>
    /// <param name="NoNotebook">The project has nowhere to write the note an Apply may be asked to leave.</param>
    internal sealed record Answer(Refusal? Refusal, string? Unknown = null, string? Status = null,
        bool NoNotebook = false);

    internal static Answer Read(string projectPath, string proposalId, Actor actor, string? parserPath = null)
    {
        try
        {
            using var parser = parserPath is null ? null : AmbientEnvironment.Push(new Dictionary<string, string?>
            {
                [PanGlossExecutable.PathVariable] = parserPath,
            });
            string? status = null;
            var read = ProjectStoreCommand.ReadExisting(projectPath,
                CommandOutcome<Answer>.Success(new Answer(null, "The project has no Motif store.")),
                (database, project) =>
                {
                    var answer = Judge(database, project, proposalId, actor, parserPath, value => status = value);
                    return CommandOutcome<Answer>.Success(answer);
                });
            var result = read.Succeeded ? read.Value! : new Answer(null, read.Refusal!.Message);
            return result with { Status = status };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new Answer(null, exception.Message);
        }
    }

    private static Answer Judge(MotifDatabase database, ProjectLocator project, string proposalId, Actor actor,
        string? parserPath, Action<string> found)
    {
        var path = project.FullFwDataPath;
        var repository = new ProposalRepository(database);
        var id = ProposalCommands.NormalizeId(proposalId);
        var canonical = CanonicalId.Parse(id);
        var record = repository.Get(canonical);
        found(record.Status);

        // A stand-in message: the one an agent must give is its own to write, and no check here reads it.
        var target = new PendingChangesWorkflow.ApplyTarget(path, id, null, Force: false,
            PendingChangesWorkflow.DryRunSource.Trial, actor, new ApplyAttribution("Apply"));
        var read = PendingChangesWorkflow.ReadApplyIdentity(database, project, target, parserPath);
        if (!read.Succeeded) return new(read.Refusal);
        var identity = read.Value!;
        if (identity.NothingToApply) return new(null);

        using var saved = new SavedProjectRead(project);
        var cache = saved.Read((_, loaded) => loaded);
        var applied = record.Status == ManifestStatus.Applied;
        var inLog = record.DraftName is null &&
            ProjectAppliedLog.TryFindByProposalId(cache, canonical.ToGuid(), out _);
        var content = identity.Content!;
        if (!applied && !inLog)
        {
            if (PendingChangesWorkflow.CheckSavedProject(database, project, identity, actor, cache) is { } fromProject)
                return new(fromProject);
            var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))?.Token;
            var fit = ProposalCommands.PreflightOnCache(cache, id, id, content, baseline);
            if (!fit.Succeeded) return new(fit.Refusal);
            if (PendingChangesWorkflow.FitRefusal(fit.Value!.Changes) is { } unfit) return new(unfit);
        }

        if (record.DraftName is { } draftName)
        {
            var judged = ProposalCommands.JudgeDraft(database, project, repository, draftName, record,
                reachesReviewer: true, ProposalTexts.Check);
            if (judged.Refusal is not null) return new(judged.Refusal);
            content = judged.Envelope!;
            record = record with
            {
                DraftName = null, ProposalJson = judged.ProposalJson, IntentDigest = IntentDigest.Compute(content),
                Status = ManifestStatus.Proposed,
            };
        }
        else if (!applied)
        {
            content = repository.GetFinalized(canonical).Envelope;
        }

        SIL.Motif.Model.DryRun.DryRun? bound = null;
        if (!applied && !inLog)
        {
            var (binding, dryRun) = PendingChangesWorkflow.JudgeTrialBinding(database, project, id, parserPath, cache,
                record);
            if (binding is not null) return new(binding);
            bound = dryRun;
        }

        if (ProposalCommands.ClosedStatusRefusal(record, id) is { } closed) return new(closed);
        if (!applied && ProjectReconciliationMarker.Exists(path))
            return new(inLog ? null : ProposalCommands.ReconciliationNeededRefusal(project, id));
        if (ApplyAdmission.Check(new ApplyAdmissionContext(database, project, canonical, () => content.Operations, actor,
                record.IsPendingChanges, applied, record, content, target.Attribution, Cache: cache),
                ApplyAdmissionPhase.All) is { } admission)
            return new(admission);
        if (applied)
            return new(ProposalApplier.FindAlreadyApplied(cache, content) is null
                ? ProposalCommands.AppliedNotInProjectRefusal(id) : null);

        var manifest = ProposalRecordMapping.ToManifest(record);
        if (bound is not null) manifest.Anchor = bound.Anchor;
        if (manifest.Anchor is null) return new(ProposalCommands.DryRunMissingRefusal(id));
        var authorization = ApplyAuthorization.Evaluate(database, project, record, content, manifest, actor, null, null,
            judgeGate: true, gateAlreadyAdmitted: actor.IsAgent, live: cache,
            configuration: new ProjectConfigurationReader().Read(project), admissionAlreadyChecked: true);
        var refusal = ProposalCommands.AuthorizationRefusal(authorization, project, id, applied: false, force: false);
        if (refusal is not null) return new(refusal);
        if (File.Exists(path + ".lock"))
            return new(null, "FieldWorks has the project open, or left its lock file, and Apply needs it closed.");
        var reviewed = authorization.BoundDryRun ?? ProposalCommands.FindAnchoredDryRun(database, project, manifest);
        var change = Change(cache, project, proposalId, content, manifest.Anchor, actor, reviewed);
        return new(change, NoNotebook: !ApplyNoteWriter.CanWrite(cache));
    }

    // Last, because running the operations changes the private copy. Nothing saves it.
    private static Refusal? Change(LcmCache cache, ProjectLocator project, string proposalId, Proposal content,
        SIL.Motif.Model.DryRun.BoundDryRunAnchor anchor, Actor actor, SIL.Motif.Model.DryRun.DryRun? reviewed)
    {
        var id = ProposalCommands.NormalizeId(proposalId);
        try
        {
            if (ProposalApplier.FindAlreadyApplied(cache, content) is not null) return null;
            var patterns = ApplyStaleLinks.Snapshot(cache);
            if (patterns.Count == 0 && !content.Operations.Any(operation =>
                    operation.Kind.StartsWith("guide/pattern/", StringComparison.Ordinal)))
            {
                ProposalApplier.RequirePreconditions(cache, content, anchor);
                return null;
            }
            try
            {
                ProposalApplier.Apply(cache, content, anchor, string.Empty, "Apply", ApplyModes.Of(actor), null,
                    reviewed?.ExpectedEffects, checkAfterState: after => ApplyStaleLinks.Verify(id, patterns, after));
            }
            catch (Exception exception) when (exception is not (ProposalRefusalException or
                AppliedContentMismatchException or OperationCanceledException))
            {
                throw new InvalidOperationException(
                    "The change could not be tried on a copy of the project: " + exception.Message, exception);
            }
            return null;
        }
        catch (AppliedContentMismatchException mismatch)
        {
            return ProposalCommands.AppliedContentMismatchRefusal(project, proposalId, mismatch);
        }
        catch (ProposalRefusalException refused)
        {
            return ProposalRefusals.ToRefusal(refused, ("proposalId", proposalId));
        }
    }
}
