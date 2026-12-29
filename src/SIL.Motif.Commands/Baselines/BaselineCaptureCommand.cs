using ProjectWritingSystemsUnavailableException = SIL.Motif.Projection.ProjectWritingSystemsUnavailableException;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Threading;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Baselines;

/// <summary>Which project's saved file to read, and whether the capture may leave deferred work behind.</summary>
/// <param name="ProjectPath">The project's saved <c>.fwdata</c> path.</param>
/// <param name="NoBackground">True captures in the foreground only: no Source index or Parsimony job is queued and no runner is woken, so nothing commits after the command returns.</param>
public sealed record BaselineCaptureRequest(string ProjectPath, bool NoBackground = false);

/// <summary>
/// Captures a Baseline from a project's saved <c>.fwdata</c> — the file on disk, never the live model —
/// and publishes it synchronously as one command.
/// </summary>
/// <remarks>
/// <para>
/// A project whose saved files, Motif build and published folder all still match its current Baseline is answered
/// from that Baseline, with <see cref="BaselineCaptureResponse.ReusedExistingBytes"/> set and no copy or model load.
/// </para>
/// <para>
/// Otherwise three steps have to happen in order: copy the saved files with delete sharing so a FieldWorks rename
/// never blocks, load the copy as a scratch model to compute its semantic identity, and rename the copy into
/// place as a Baseline before recording it. Nothing here opens the live project or touches its
/// <c>.fwdata.lock</c> or <c>.bak</c> — see <see cref="SavedProjectFileCopier"/>.
/// </para>
/// <para>
/// This command is synchronous: it captures, publishes, and returns within one call. By default it also
/// queues the Source index refresh, and each front end then queues the Baseline's Parsimony summary and
/// wakes the runner. With <see cref="BaselineCaptureRequest.NoBackground"/> it queues nothing, and the front ends
/// queue and wake nothing, so no job commits after the call returns.
/// </para>
/// </remarks>
public static class BaselineCaptureCommand
{
    /// <summary>Observes each capture of this flow as it starts.</summary>
    internal static readonly AsyncLocal<Action?> StartingForTests = new();

    /// <summary>Captures and publishes a Baseline, resolving the managed root the real installation uses.</summary>
    public static CommandOutcome<BaselineCaptureResponse> Capture(BaselineCaptureRequest request) =>
        Capture(request, RunnerOptions.ResolveRoot(), TimeProvider.System);

    /// <summary>
    /// Captures and publishes a Baseline under an explicitly supplied managed root. The single-argument
    /// overload is what production code and the CLI call; this one exists so a test can supply its own
    /// disposable root rather than sharing the one real installation on the machine.
    /// </summary>
    public static CommandOutcome<BaselineCaptureResponse> Capture(BaselineCaptureRequest request, string managedRoot) =>
        Capture(request, managedRoot, TimeProvider.System);

    /// <summary>Captures and publishes a Baseline using the caller's clock.</summary>
    public static CommandOutcome<BaselineCaptureResponse> Capture(
        BaselineCaptureRequest request, string managedRoot, TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        SIL.Motif.Commands.Queries.TryWordSessions.Evict(request.ProjectPath);
        return ProjectStoreCommand.Run(request.ProjectPath, ResolveProductVersion(),
            (database, project) => CaptureWithin(database, project, request, managedRoot, timeProvider,
                cancellationToken),
            timeProvider: timeProvider);
    }

    // One capture path for the verb and for a store that recaptures a Baseline whose folder is gone.
    internal static CommandOutcome<BaselineCaptureResponse> CaptureWithin(MotifDatabase database, ProjectLocator project,
        BaselineCaptureRequest request, string managedRoot, TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        StartingForTests.Value?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        // Decided before any copy or model load: an unchanged project costs only reading and hashing its files.
        (BaselineCapturePublication Publication, DateTimeOffset SavedUtc)? unchanged;
        try
        {
            unchanged = new BaselineCapturePublisher(database, managedRoot).TryReuse(project, cancellationToken);
        }
        catch (NewerBaselineLayoutException ex) { return NewerLayoutRefused(request, ex); }
        if (unchanged is { } reused)
        {
            string? note = null;
            if (!SIL.Motif.Worker.Sources.SourceIndexRefresh.IsCurrent(database))
            {
                if (request.NoBackground) note = RefreshSourceIndex(database, request, null);
                else SIL.Motif.Worker.Sources.SourceIndexRefresh.EnqueueUnlessWaiting(database);
            }
            return Captured(database, project, managedRoot, reused.Publication, reused.SavedUtc, note);
        }
        ScratchFolder staging;
        try { staging = BaselineCapturePublisher.LendStaging(managedRoot); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return PublicationRefused(request, ex); }
        using (staging)
        {
            var sourceMetadata = ProgressSourceIdentity.Metadata(project.FullFwDataPath);
            SavedProjectFilesCopy copy;
            try
            {
                copy = new SavedProjectFileCopier()
                    .CopyAsync(project.FullFwDataPath, staging.Path, cancellationToken)
                    .GetAwaiter().GetResult();
            }
            catch (SavedProjectChangedException ex)
            {
                return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                    "baseline.source-incomplete", FailureReason.InvalidArgument, ex.Message,
                    Fact(("projectPath", request.ProjectPath))));
            }

            var sourceIdentity = ProgressSourceIdentity.CapturedCopy(copy.FwDataPath, project.FullFwDataPath,
                sourceMetadata)?.Serialize();
            string projectIdentity;
            string semanticDigest;
            ProjectSummarySnapshot projectSummary;
            TextWordsProjection textWordsProjection;
            IReadOnlyList<SIL.Motif.Scripture.SourceListEntry> sources = [];
            try
            {
                using var cache = new FwDataProjectLoader().LoadScratchCache(copy.Copy);
                sources = SIL.Motif.Scripture.SourceList.Read(cache);
                projectIdentity = cache.LangProject.Guid.ToString("D");
                semanticDigest = BaselineSemanticDigest.Compute(cache, cancellationToken);
                projectSummary = ProjectSummaryReader.Read(cache);
                try
                {
                    textWordsProjection = TextWordsProjectionBuilder.Build(cache, cancellationToken, includeCoverage: true);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or ProjectWritingSystemsUnavailableException))
                {
                    return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                        "baseline.text-words-unreadable", FailureReason.Refused,
                        "Motif could not read the Texts of the saved project: " + ex.Message,
                        Fact(("projectPath", request.ProjectPath))));
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ProjectWritingSystemsUnavailableException))
            {
                return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                    "baseline.copy-unloadable", FailureReason.InvalidArgument, ex.Message,
                    Fact(("projectPath", request.ProjectPath))));
            }

            BaselineCapturePublication publication;
            try
            {
                publication = new BaselineCapturePublisher(database, managedRoot).Publish(
                    project, copy.FwDataPath, projectIdentity, semanticDigest,
                    timeProvider.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    copy.SourceLastWriteUtc, textWordsProjection, cancellationToken, projectSummary,
                    sourceIdentity);
            }
            catch (NewerBaselineLayoutException ex)
            {
                return NewerLayoutRefused(request, ex);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return PublicationRefused(request, ex);
            }
            // The index build copies the project folder, which must not meet a locked owner record inside it.
            staging.Dispose();

            var indexNote = RefreshSourceIndex(database, request, sources);
            return Captured(database, project, managedRoot, publication, copy.SourceLastWriteUtc, indexNote);
        }
    }

    // Foreground-only: build the Source index now, queue nothing; a failed build is named, not fatal.
    private static string? RefreshSourceIndex(MotifDatabase database, BaselineCaptureRequest request,
        IReadOnlyList<SIL.Motif.Scripture.SourceListEntry>? sources)
    {
        if (!request.NoBackground)
        {
            SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(database, sources);
            return null;
        }
        var failure = SIL.Motif.Worker.Sources.SourceIndexRefresh.BuildInForeground(database, sources);
        return failure is null
            ? null
            : "The Baseline was captured, but the Source index could not be built in the foreground and stays " +
                "pending-foreground (" + failure + "). Capture without --no-background to refresh it.";
    }

    private static CommandOutcome<BaselineCaptureResponse> Captured(MotifDatabase database, ProjectLocator project,
        string managedRoot,
        BaselineCapturePublication publication, DateTimeOffset savedUtc, string? indexNote)
    {
        var registrationFailure = RecordKnownProject(managedRoot, project);
        var held = File.Exists(project.FullFwDataPath + ".lock");
        var current = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
        return CommandOutcome<BaselineCaptureResponse>.Success(new BaselineCaptureResponse(
            publication.Token, publication.FwDataPath, savedUtc, held,
            publication.ReusedExistingBytes, registrationFailure, indexNote,
            current is null ? null : LostGenreWarnings.Of(current.Summary)));
    }

    private static CommandOutcome<BaselineCaptureResponse> NewerLayoutRefused(
        BaselineCaptureRequest request, NewerBaselineLayoutException exception)
    {
        var facts = Fact(
            ("projectPath", request.ProjectPath),
            ("layoutVersion", exception.LayoutVersion.ToString(CultureInfo.InvariantCulture)),
            ("supportedLayoutVersion", exception.SupportedVersion.ToString(CultureInfo.InvariantCulture)),
            ("next", "Use the newer Motif version that created this Baseline, or a later version."));
        return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
            RefusalCodes.BaselineNewerLayout, FailureReason.Refused, exception.Message, facts));
    }

    private static CommandOutcome<BaselineCaptureResponse> PublicationRefused(
        BaselineCaptureRequest request, Exception exception)
    {
        var facts = Fact(("projectPath", request.ProjectPath));
        if (exception is InvalidDataException)
            return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                "baseline.owned-root-violation", FailureReason.StoreInconsistent, exception.Message, facts));
        ProjectStoreCommand.AddPublicationFacts(facts, exception);
        return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
            "baseline.busy", FailureReason.Busy, exception.Message, facts));
    }

    // A captured project is one the machine knows about, whichever front end captured it (ADR 0018).
    private static KnownProjectRegistrationFailure? RecordKnownProject(string managedRoot, ProjectLocator project)
    {
        var failure = KnownProjectRecorder.TryRecord(managedRoot, project);
        return failure is null
            ? null
            : new KnownProjectRegistrationFailure(
                "The capture succeeded and was published, but machine-store registration failed for '" +
                MotifDataPaths.MachineDatabase(MachineScope.FullPath(managedRoot)) + "': " + failure.Message);
    }

    private static string ResolveProductVersion() => MotifProductVersion.CurrentText;

    private static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }
}
