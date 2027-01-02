using System.Text.Json;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>
    /// Stages a new Source in the pending changes. A <c>Folder</c> is recorded in the local file at once, because it
    /// never reaches the project; the folder must exist.
    /// </summary>
    public static CommandOutcome<SourceStageResponse> StageSourceAdd(SourceAddRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.CheckDirectory(request.Folder, request.ProjectPath, actor, argument: "folder") is { } folderRefused)
            return CommandOutcome<SourceStageResponse>.Refused(folderRefused);
        if (ReadFileGuard.Check(request.Bundle, request.ProjectPath, actor, argument: "bundle") is { } bundleRefused)
            return CommandOutcome<SourceStageResponse>.Refused(bundleRefused);
        if (!string.IsNullOrWhiteSpace(request.Path))
        {
            var cwd = MachineScope.CurrentDirectory;
            string candidate;
            try
            {
                candidate = Path.IsPathRooted(request.Path) || string.IsNullOrWhiteSpace(request.ProjectPath)
                    ? request.Path
                    : Path.GetFullPath(request.Path, Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(request.ProjectPath, cwd))!, "corpora"));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            { candidate = request.Path; }
            if (ReadFileGuard.CheckDirectory(candidate, request.ProjectPath, actor, cwd, argument: "path") is { } pathRefused)
                return CommandOutcome<SourceStageResponse>.Refused(pathRefused);
        }
        if (request.Folder is not null && !Directory.Exists(request.Folder))
            return CommandOutcome<SourceStageResponse>.Refused(new Refusal(RefusalCodes.SourceFolderMissing,
                FailureReason.NotFound, $"The folder '{request.Folder}' does not exist on this machine.",
                new Dictionary<string, string> { ["path"] = request.Folder }));
        var id = request.Id?.Trim() ?? "";
        var kind = request.Kind.Trim().ToLowerInvariant();
        if (request.Provenance is not null && kind != "corpus")
            return CommandOutcome<SourceStageResponse>.Refused(new Refusal(RefusalCodes.SourceKindUnsupported,
                FailureReason.InvalidArgument, "Provenance flags (--uri, --tokeniser, --may-derive and the like) describe a corpus Source; pass --kind corpus."));
        if (request.Bundle is not null && kind != "corpus")
            return CommandOutcome<SourceStageResponse>.Refused(new Refusal(RefusalCodes.SourceKindUnsupported,
                FailureReason.InvalidArgument, "--bundle takes in the Documents of a corpus Source; pass --kind corpus."));
        if (request.Bundle is not null)
        {
            var problem = CheckBundle(request.Bundle, id, actor, request.ProjectPath) ?? BundleOnExisting(request.ProjectPath, id);
            if (problem is not null) return CommandOutcome<SourceStageResponse>.Refused(problem);
        }
        var folder = request.Folder is null ? null : MachineScope.FullPath(request.Folder);
        var staged = StageSource(request.ProjectPath, new AddSourceDefinition(), id, "source-add", $"Add Source {id}",
            new
            {
                id, name = request.Name, versification = request.Versification, context = request.Context,
                kind = request.Kind.Trim().ToLowerInvariant(), path = request.Path ?? "", origin = request.Origin ?? "",
                licence = request.Licence ?? "", filter = request.Filter ?? "",
            },
            actor, folder);
        if (staged.Succeeded && Path.IsPathRooted(request.Path ?? ""))
            staged = CommandOutcome<SourceStageResponse>.Success(staged.Value! with { Diagnostics = [MachineLocalPath(request.Path!)] });
        if (!staged.Succeeded || kind != "corpus") return staged;
        // A corpus of this id already in the store is adopted, not refused.
        var existing = CorpusCommands.ShowCorpus(new SIL.Motif.Commands.Requests.ShowCorpusRequest(request.ProjectPath, MotifProductVersion.CurrentText, id));
        if (existing.Succeeded) return staged;
        if (request.Bundle is not null)
        {
            var taken = CorpusCommands.AddBundle(new AddCorpusBundleRequest(request.ProjectPath, MotifProductVersion.CurrentText, request.Bundle), actor);
            return taken.Succeeded ? staged : CommandOutcome<SourceStageResponse>.Refused(taken.Refusal!);
        }
        var recorded = CorpusCommands.AddCorpus(CorpusRequest(request, id));
        return recorded.Succeeded ? staged : CommandOutcome<SourceStageResponse>.Refused(recorded.Refusal!);
    }

    // A stored corpus of this id would ignore the bundle, so the add is refused before staging.
    private static Refusal? BundleOnExisting(string projectPath, string id) =>
        CorpusCommands.ShowCorpus(new SIL.Motif.Commands.Requests.ShowCorpusRequest(projectPath, MotifProductVersion.CurrentText, id)).Succeeded
            ? new Refusal(RefusalCodes.SourceBundleOnExisting, FailureReason.Refused,
                $"Corpus '{id}' already exists, so its bundle would be ignored. Remove the stored corpus first, or add the bundle under a new id.",
                new Dictionary<string, string> { ["corpusId"] = id })
            : null;

    // A bundle names its own corpus; the Source of that corpus has the same id, so the sidecar and the item agree.
    private static Refusal? CheckBundle(string bundlePath, string id, Actor actor, string projectPath)
    {
        try
        {
            var bundle = SIL.Motif.Host.Corpus.CorpusBundle.ReadFile(bundlePath);
            if (ReadFileGuard.CheckBundleSources(bundle, projectPath, actor) is { } sourceRefused)
                return sourceRefused;
            return string.Equals(bundle.CorpusId, id, StringComparison.OrdinalIgnoreCase) ? null
                : new Refusal("corpus.bundle-invalid", FailureReason.InvalidArgument,
                    $"The bundle is the corpus '{bundle.CorpusId}', so its Source id is '{bundle.CorpusId}', not '{id}'.",
                    new Dictionary<string, string> { ["bundlePath"] = bundlePath, ["corpusId"] = bundle.CorpusId });
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or ArgumentException or IOException
                                              or System.Text.Json.JsonException)
        {
            var message = actor.IsAgent ? "The corpus bundle could not be read or is invalid." : exception.Message;
            return new Refusal("corpus.bundle-invalid", FailureReason.InvalidArgument, message,
                new Dictionary<string, string> { ["bundlePath"] = actor.IsAgent ? Path.GetFileName(bundlePath) : bundlePath });
        }
    }

    private static SourceStageDiagnostic MachineLocalPath(string path) => new(SourceStageDiagnosticCodes.MachineLocalPath,
        $"The Source path {path} is absolute, so this Source is machine-local: it is not copied with the project, and every other machine needs the same path. " +
        "To make it travel with the project, copy the file into the project's corpora folder and register it with a relative path.", path);

    // The sidecar is named by the Source id, so the Documents of a corpus Source are found from its item.
    private static AddCorpusRequest CorpusRequest(SourceAddRequest request, string id)
    {
        var provenance = request.Provenance ?? new SourceCorpusProvenance();
        var any = provenance.MayDerive is not null || provenance.MayRedistribute is not null ||
            provenance.MayUseCommercially is not null || provenance.RequiresAttribution is not null || provenance.LicenceBasis is not null;
        var capabilities = any
            ? new SIL.Motif.Host.Corpus.LicenceCapabilities(provenance.MayRedistribute, provenance.MayDerive, provenance.MayUseCommercially,
                provenance.RequiresAttribution ?? true, provenance.LicenceBasis ?? "stated on the command line, source unrecorded")
            : SIL.Motif.Host.Corpus.LicenceCapabilities.Unknown();
        return new AddCorpusRequest(request.ProjectPath, MotifProductVersion.CurrentText, id,
            string.IsNullOrWhiteSpace(request.Origin) ? request.Name : request.Origin, provenance.Uri, request.Licence, capabilities,
            provenance.Tokeniser ?? "motif-basic", provenance.TokeniserVersion ?? "1", provenance.TokeniserNotes);
    }

    private static CommandOutcome<SourceStageResponse> StageSource(
        string projectPath, IComposerDefinition definition, string source, string kind, string summary,
        object authoredInput, Actor actor, string? folder = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        // Refused before the pending Draft is created.
        if (PersonOnlyComposerRefusal(definition.Verb, actor.IsAgent) is { } personOnly)
            return CommandOutcome<SourceStageResponse>.Refused(personOnly);
        return ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = PendingChanges.DraftName;
            try
            {
                draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                var authored = JsonSerializer.SerializeToElement(authoredInput);
                var step = ComposeStep.From(definition, authored) with
                {
                    CitesGuide = false,
                    PendingRow = new PendingRowSpec(SourceChangeFit.Domain, kind, source.Trim(), summary),
                };
                var composed = Single(ComposeStepsIntoDraft(database, project, draftName, [step], actor));
                if (!composed.Succeeded) return CommandOutcome<SourceStageResponse>.Refused(composed.Refusal!);
                if (folder is not null)
                    ScriptureLocalStore.ForInstallation().SetSourcePath(ProjectWorkspaceKey.Compute(project), source.Trim(), folder);
                return CommandOutcome<SourceStageResponse>.Success(
                    new SourceStageResponse(source.Trim(), draftName, composed.Value!.Operations, folder));
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<SourceStageResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not (ProjectWritingSystemsUnavailableException or OutOfMemoryException))
            {
                return CommandOutcome<SourceStageResponse>.Refused(DraftInvalid(exception.Message, ("draftName", draftName)));
            }
        });
    }

    /// <summary>Stages clearing the approval at one Occurrence, which returns it to a guess.</summary>
    public static CommandOutcome<SourceApprovalStageResponse> StageSourceClearApproval(SourceClearApprovalRequest request, Actor actor) =>
        StageApprovals(request.ProjectPath, request.Source, request.Anchor, false, actor,
            (scope, entry) => [(request.Anchor, new { source = request.Source, anchor = request.Anchor, action = SetOccurrenceApprovalDefinition.ClearAction })],
            $"Clear the approval at {request.Anchor} in Source {request.Source}");

    /// <summary>
    /// Stages the approval of an Occurrence, and with <c>Bulk</c> of every other Occurrence of the same wordform in the
    /// Source that is not already approved or stale. Everything is staged in the pending Draft; nothing is applied.
    /// </summary>
    public static CommandOutcome<SourceApprovalStageResponse> StageSourceApprove(SourceApproveRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        JsonElement? reading = null;
        if (request.Reading is not null)
        {
            try { reading = JsonDocument.Parse(request.Reading).RootElement.Clone(); }
            catch (JsonException exception)
            {
                return CommandOutcome<SourceApprovalStageResponse>.Refused(new Refusal(RefusalCodes.SourceAnalysisNeeded,
                    FailureReason.InvalidArgument, "The reading is not valid JSON: " + exception.Message));
            }
        }
        object Intent(string anchor, bool bulk) => new
        {
            source = request.Source, anchor, action = SetOccurrenceApprovalDefinition.ApproveAction,
            analysis = request.Analysis, wordform = request.Wordform, reading, bulk,
        };
        return StageApprovals(request.ProjectPath, request.Source, request.Anchor, true, actor, (scope, entry) =>
        {
            var anchors = new List<(string, object)> { (request.Anchor, Intent(request.Anchor, false)) };
            if (!request.Bulk) return anchors;
            var locator = SIL.Motif.Runner.Operations.ScriptureApprovalDocument.IsAnchor(request.Anchor)
                ? SIL.Motif.Runner.Operations.ScriptureApprovalDocument.PassageOf(request.Anchor) : "";
            if (scope.Passage(entry, locator) is not { } passage) return anchors;
            // Words are numbered with the project's tokeniser, as the Source index numbers them.
            var others = ProjectReadCache.ReadSaved(scope.Project, (_, cache) =>
            {
                var tokeniser = SourceApprovals.Tokeniser(cache);
                var target = ParatextPassages.Tokenize(passage, tokeniser).FirstOrDefault(word => word.Anchor == request.Anchor);
                if (target is null) return new List<string>();
                var wanted = SetOccurrenceApprovalDefinition.Normal(target.Surface);
                return scope.AllPassages(entry).SelectMany(each => ParatextPassages.Tokenize(each, tokeniser))
                    .Where(word => word.Anchor != request.Anchor && SetOccurrenceApprovalDefinition.Normal(word.Surface) == wanted)
                    .Select(word => word.Anchor).ToList();
            });
            anchors.AddRange(others.Select(other => (other, Intent(other, true))));
            return anchors;
        }, $"Approve {request.Anchor} in Source {request.Source}" + (request.Bulk ? " and the same wordform elsewhere" : ""));
    }

    private static CommandOutcome<SourceApprovalStageResponse> StageApprovals(
        string projectPath, string source, string anchor, bool approving, Actor actor,
        Func<ComposeProjectScope, string, IReadOnlyList<(string Anchor, object Intent)>> plan, string summary)
    {
        ArgumentNullException.ThrowIfNull(actor);
        // Refused before the pending Draft is created and the Source is read.
        if (PersonOnlyComposerRefusal(new SetOccurrenceApprovalDefinition().Verb, actor.IsAgent) is { } personOnly)
            return CommandOutcome<SourceApprovalStageResponse>.Refused(personOnly);
        return ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = PendingChanges.DraftName;
            try
            {
                draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                using var scopeHandle = ComposeProjectScope.Ensure(database, project);
                var scope = ComposeProjectScope.Current!;
                var id = source.Trim();
                var steps = plan(scope, id).Select(item => ComposeStep.From(new SetOccurrenceApprovalDefinition(),
                    JsonSerializer.SerializeToElement(item.Intent)) with
                {
                    CitesGuide = false,
                    PendingRow = new PendingRowSpec(SourceApprovalFit.Domain, approving ? "source-approve" : "source-clear",
                        id, item.Anchor == anchor ? summary : $"Approve {item.Anchor} in Source {id}"),
                }).ToArray();
                var composed = ComposeStepsIntoDraft(database, project, draftName, steps, actor);
                if (!composed.Succeeded) return CommandOutcome<SourceApprovalStageResponse>.Refused(composed.Refusal!);
                var operations = composed.Value!.SelectMany(step => step.Operations).ToArray();
                var chapters = scope.Approved.Concat(scope.Cleared)
                    .Select(SIL.Motif.Runner.Operations.ScriptureApprovalDocument.PassageOf).Distinct().Count();
                int Skipped(OccurrenceSkip reason) => scope.Skipped.Count(pair => pair.Value == reason);
                return CommandOutcome<SourceApprovalStageResponse>.Success(new SourceApprovalStageResponse(id, draftName,
                    scope.Approved.Count, scope.Cleared.Count, chapters, Skipped(OccurrenceSkip.AlreadyApproved),
                    Skipped(OccurrenceSkip.ApprovedOtherwise), Skipped(OccurrenceSkip.Stale), scope.Conflicts.ToArray(), operations)
                {
                    AddsApprovalsField = scope.AddsApprovalsField,
                });
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<SourceApprovalStageResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (SIL.Motif.Runner.Execution.ProposalRefusalException refusal)
            {
                return CommandOutcome<SourceApprovalStageResponse>.Refused(ProposalRefusals.ToRefusal(refusal));
            }
            catch (Exception exception) when (exception is not (ProjectWritingSystemsUnavailableException or OutOfMemoryException))
            {
                return CommandOutcome<SourceApprovalStageResponse>.Refused(DraftInvalid(exception.Message, ("draftName", draftName)));
            }
        });
    }
}
