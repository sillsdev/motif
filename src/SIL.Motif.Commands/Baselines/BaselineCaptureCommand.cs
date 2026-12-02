using ProjectWritingSystemsUnavailableException = SIL.Motif.Projection.ProjectWritingSystemsUnavailableException;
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
/// Four steps have to happen in order: copy the saved files with delete sharing so a FieldWorks rename
/// never blocks, load the copy as a scratch model to compute its semantic identity, zip the copy into a
/// transport bundle, and publish that bundle atomically before recording it. Nothing here opens the
/// live project or touches its <c>.fwdata.lock</c> or <c>.bak</c> — see <see cref="SavedProjectFileCopier"/>.
/// </para>
/// <para>
/// This command is synchronous: it captures, publishes, and returns within one call. By default it also
/// queues the Source index refresh, and each front end then queues the Parsimony Baseline bundle prebuild and
/// wakes the runner. With <see cref="BaselineCaptureRequest.NoBackground"/> it queues nothing, and the front ends
/// queue and wake nothing, so no job commits after the call returns.
/// </para>
/// </remarks>
public static class BaselineCaptureCommand
{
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
        BaselineCaptureRequest request, string managedRoot, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        SIL.Motif.Commands.Queries.TryWordSessions.Evict(request.ProjectPath);
        return ProjectStoreCommand.Run(request.ProjectPath, ResolveProductVersion(), (database, project) =>
        {
            var staging = Path.Combine(managedRoot, "captures");
            Directory.CreateDirectory(staging);
            var captureDirectory = Path.Combine(staging, Guid.NewGuid().ToString("N"));
            var bundlePath = captureDirectory + ".zip";
            try
            {
                var sourceMetadata = ProgressSourceIdentity.Metadata(project.FullFwDataPath);
                SavedProjectFilesCopy copy;
                try
                {
                    copy = new SavedProjectFileCopier()
                        .CopyAsync(project.FullFwDataPath, captureDirectory, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidDataException ex)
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
                IReadOnlyList<RegressionObjectsPublish.Row> regressionObjects;
                IReadOnlyList<SIL.Motif.Scripture.SourceListEntry> sources = [];
                try
                {
                    using var cache = new FwDataProjectLoader().LoadScratchCache(copy.FwDataPath);
                    try { sources = SIL.Motif.Scripture.SourceList.Read(cache); }
                    catch (SIL.Motif.Scripture.SourceListAmbiguousException) { }
                    projectIdentity = cache.LangProject.Guid.ToString("D");
                    semanticDigest = BaselineSemanticDigest.Compute(cache, CancellationToken.None);
                    projectSummary = ProjectSummaryReader.Read(cache);
                    regressionObjects = RegressionObjectsPublish.Prepare(database, cache, semanticDigest);
                    try
                    {
                        textWordsProjection = TextWordsProjectionBuilder.Build(cache, CancellationToken.None, includeCoverage: true);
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
                    string bundleDigest;
                    using (var destination = File.Create(bundlePath))
                    {
                        // Stamp from the source's save time; the copy's own is now, rehashing every capture.
                        bundleDigest = new BaselineBundleWriter()
                            .WriteAsync(copy.FwDataPath, copy.WritingSystemPaths, destination,
                                CancellationToken.None, copy.SourceLastWriteUtc)
                            .GetAwaiter().GetResult();
                    }
                    var declaredToken = new BaselineToken(
                        projectIdentity, semanticDigest, BaselineSemanticDigest.ProjectionVersion,
                        timeProvider.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture), bundleDigest);

                    publication = new BaselineCapturePublisher(database, managedRoot)
                        .PublishAsync(project, bundlePath, declaredToken, copy.SourceLastWriteUtc,
                            textWordsProjection, CancellationToken.None, projectSummary, sourceIdentity, regressionObjects)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidDataException ex)
                {
                    return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                        "baseline.owned-root-violation", FailureReason.StoreInconsistent, ex.Message,
                        Fact(("projectPath", request.ProjectPath))));
                }
                catch (IOException ex)
                {
                    var facts = Fact(("projectPath", request.ProjectPath));
                    ProjectStoreCommand.AddPublicationFacts(facts, ex);
                    return CommandOutcome<BaselineCaptureResponse>.Refused(new Refusal(
                        "baseline.busy", FailureReason.Busy, ex.Message, facts));
                }

                // Foreground-only: build the Source index now, queue nothing; a failed build is named, not fatal.
                string? indexNote = null;
                if (request.NoBackground)
                {
                    var indexFailure = SIL.Motif.Worker.Sources.SourceIndexRefresh.BuildInForeground(database, sources);
                    if (indexFailure is not null)
                        indexNote = "The Baseline was captured, but the Source index could not be built in the foreground and " +
                            "stays pending-foreground (" + indexFailure + "). Capture without --no-background to refresh it.";
                }
                else SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(database, sources);
                var registrationFailure = RecordKnownProject(managedRoot, project);

                var held = File.Exists(project.FullFwDataPath + ".lock");
                return CommandOutcome<BaselineCaptureResponse>.Success(new BaselineCaptureResponse(
                    publication.Token, publication.FwDataPath, copy.SourceLastWriteUtc, held,
                    publication.ReusedExistingBytes, registrationFailure, indexNote));
            }
            finally
            {
                DeleteDirectory(captureDirectory);
                DeleteFile(bundlePath);
            }
        }, timeProvider: timeProvider);
    }

    // A captured project is one the machine knows about, whichever front end captured it (ADR 0018).
    private static KnownProjectRegistrationFailure? RecordKnownProject(string managedRoot, ProjectLocator project)
    {
        var failure = KnownProjectRecorder.TryRecord(managedRoot, project);
        return failure is null
            ? null
            : new KnownProjectRegistrationFailure(
                "The capture succeeded and was published, but machine-store registration failed for '" +
                Path.Combine(Path.GetFullPath(managedRoot), "motif.db") + "': " + failure.Message);
    }

    private static void DeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void DeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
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
