using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SIL.LCModel;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Baselines;

/// <summary>
/// Captures a project's Baseline and publishes it, as one step.
/// </summary>
/// <remarks>
/// <para>
/// Four things have to happen in order and all four have to happen: write the bundle from a saved cache,
/// verify the bytes against the token the writer declared, publish the verified bundle atomically under
/// its digest, and record the publication so a Dry Run can find it. Performing three of them leaves a
/// project that reports a fresh Baseline and has none.
/// </para>
/// <para>
/// They live here rather than in the caller because the order and the completeness are the whole content
/// of the operation — a caller holding four collaborators has to know all four, and knowing three is
/// indistinguishable from success.
/// </para>
/// <para>
/// <b>Two different things are called a project identity, and confusing them publishes a bundle into the
/// wrong root.</b> A Baseline is filed under LibLCM's own project GUID, which is what
/// <c>BaselineBundleWriter</c> stamps into the token it returns.
/// <see cref="ProjectLocator.FieldWorksProjectIdentity"/> is a file-stem-shaped name for finding a project
/// on disk, and renaming or copying the file changes it. This module derives the destination identity from
/// the open model so a caller cannot supply the wrong one.
/// </para>
/// </remarks>
public sealed class BaselineRefresh
{
    private readonly BaselineRepository _baselines;
    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly ConditionalWeakTable<LcmCache, ProgressSidecarIdentity> _loadedSidecars = new();
    // LoadProject saw the source before copying it; a cache not from it is read live.
    private readonly ConditionalWeakTable<LcmCache, CopiedSource> _copies = new();

    // The copy folder and what was seen of its source before the copy.
    private sealed record CopiedSource(string Directory, ProgressFileStamp[] Metadata, DateTimeOffset SavedUtc,
        SIL.Motif.Host.PanGloss.WorkerMutexOwner? CaptureLease);

    /// <summary>Creates a refresh that publishes into one runner-owned Baseline root.</summary>
    internal BaselineRefresh(BaselineRepository baselines, string root, TimeProvider? clock = null)
    {
        _baselines = baselines ?? throw new ArgumentNullException(nameof(baselines));
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("A Baseline root is required.", nameof(root));
        _root = root;
        _clock = clock ?? TimeProvider.System;
    }

    // A copy, so an older-model project is captured without its file being rewritten.
    internal LcmCache LoadProject(ProjectLocator project)
    {
        var sidecars = ProgressSourceIdentity.CaptureSidecars(project.FullFwDataPath);
        var metadata = ProgressSourceIdentity.Metadata(project.FullFwDataPath);
        var staging = SIL.Motif.Host.MotifDataPaths.Captures(_root);
        Directory.CreateDirectory(staging);
        var copyDirectory = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        var captureLease = SIL.Motif.Host.PanGloss.AssessmentRunLock.Create(copyDirectory);
        try
        {
            _ = captureLease.TryAcquire();
            var copy = new SavedProjectFileCopier()
                .CopyAsync(project.FullFwDataPath, copyDirectory, CancellationToken.None).GetAwaiter().GetResult();
            var cache = new FwDataProjectLoader().LoadScratchCache(copy.Copy);
            _copies.Add(cache, new CopiedSource(copyDirectory, metadata, copy.SourceLastWriteUtc, captureLease));
            if (sidecars?.Current(project.FullFwDataPath) == true) _loadedSidecars.Add(cache, sidecars);
            return cache;
        }
        catch
        {
            captureLease.Dispose();
            DeleteQuietly(copyDirectory);
            throw;
        }
    }

    // Called after the cache from LoadProject is disposed, so the copy's files can go.
    internal void Release(LcmCache cache)
    {
        if (_copies.TryGetValue(cache, out var copied))
        {
            copied.CaptureLease?.Dispose();
            DeleteQuietly(copied.Directory);
        }
    }

    private static void DeleteQuietly(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Captures the open project and publishes the result, returning what was published.</summary>
    /// <remarks>
    /// The cache must already be saved: the writer reads the project's files, so unsaved edits would be
    /// captured as the state before them.
    /// </remarks>
    public async Task<BaselineToken> RefreshAsync(LcmCache savedCache, ProjectLocator project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(savedCache);
        ArgumentNullException.ThrowIfNull(project);

        // Read before publishing, so a failure here cannot leave a published bundle that nothing records.
        var observed = _copies.TryGetValue(savedCache, out var copied) ? copied : null;
        var sourceMetadata = observed?.Metadata ?? ProgressSourceIdentity.Metadata(project.FullFwDataPath);
        var summary = ProjectSummaryReader.Read(savedCache);
        var textWords = TextWordsProjectionBuilder.Build(savedCache, cancellationToken, includeCoverage: true);
        var staging = SIL.Motif.Host.MotifDataPaths.Captures(_root);
        Directory.CreateDirectory(staging);
        var bundleBase = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        var bundlePath = bundleBase + ".zip";
        using var bundleLease = SIL.Motif.Host.PanGloss.AssessmentRunLock.Create(bundleBase);
        _ = bundleLease.TryAcquire();
        try
        {
            var token = await WriteAsync(savedCache, bundlePath, cancellationToken).ConfigureAwait(false);
            var transfer = Verified(bundlePath);
            // The caller saved the project before calling, so the file's own stamp is that save's time.
            var savedUtc = observed?.SavedUtc ?? new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero);
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            BaselinePublication publication = null!;
            BaselineRecord? recorded = null;
            string? previousDigest = null;
            // The lease from the existence check to the commit keeps a pending release from deleting a reused folder.
            for (var attempt = 0; recorded is null; attempt++)
            {
                publication = await new BaselineBundleReceiver().PublishVerifiedAsync(
                    transfer, token,
                    new BaselinePublicationTarget(SIL.Motif.Host.MotifDataPaths.Baselines(_root),
                        ProjectIdentityOf(savedCache)),
                    cancellationToken).ConfigureAwait(false);
                using var held = BaselineSupersede.HoldIfPresent(_root, publication.FwDataPath, cancellationToken);
                if (held is null)
                {
                    if (attempt >= 2) throw new SIL.Motif.Host.Baselines.BaselineFolderMissingException(publication.FwDataPath);
                    continue;
                }
                var source = ProgressSourceIdentity.CapturedCopy(publication.FwDataPath, project.FullFwDataPath,
                    sourceMetadata);
                var sourceIdentity = _loadedSidecars.TryGetValue(savedCache, out var loaded) &&
                    source?.SidecarDigest == loaded.Digest ? source.Serialize() : null;
                previousDigest = _baselines.GetLatestCaptured(workspaceKey)?.Token.BundleDigest;
                BaselineSupersede.MarkReplacement(_root, workspaceKey, previousDigest, publication.Token.BundleDigest);
                EntryOwners.Record(_root, SIL.Motif.Host.MotifDataPaths.BaselinesFolder,
                    publication.Token.BundleDigest, _baselines.Database.FullPath);
                recorded = _baselines.Record(workspaceKey, publication, _clock.GetUtcNow(), savedUtc,
                    textWords, summary, sourceIdentity);
            }
            BaselineSupersede.ReleaseReplaced(_baselines.Database, _root, workspaceKey, previousDigest,
                recorded.Token.BundleDigest);
            var sources = SIL.Motif.Scripture.SourceList.Read(savedCache);
            SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(_baselines.Database, sources);
            return publication.Token;
        }
        finally
        {
            // The staged bundle is consumed by publication; leaving it would grow without bound.
            try { File.Delete(bundlePath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // LibLCM's project GUID, not the locator's file-stem identity: see this type's remarks.
    private static string ProjectIdentityOf(LcmCache savedCache) =>
        savedCache.LangProject.Guid.ToString("D");

    private static async Task<BaselineToken> WriteAsync(LcmCache savedCache, string bundlePath,
        CancellationToken cancellationToken)
    {
        using var destination = File.Create(bundlePath);
        return await new BaselineBundleWriter().WriteAsync(savedCache, destination, cancellationToken)
            .ConfigureAwait(false);
    }

    /// Hashes what actually landed on disk rather than trusting what the writer reported writing.
    private static VerifiedBinaryTransfer Verified(string bundlePath)
    {
        using var stream = File.OpenRead(bundlePath);
        using var sha = SHA256.Create();
        var digest = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        return new VerifiedBinaryTransfer(Guid.NewGuid().ToString("N"), bundlePath, stream.Length, digest);
    }
}
