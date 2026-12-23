using SIL.Motif.Host;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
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
/// Three things have to happen in order and all three have to happen: copy the saved project, rename the copy
/// into place under the digest of its files, and record the publication so a Dry Run can find it. Performing
/// two of them leaves a project that reports a fresh Baseline and has none.
/// </para>
/// <para>
/// They live here rather than in the caller because the order and the completeness are the whole content
/// of the operation — a caller holding the collaborators has to know all of them, and knowing all but one is
/// indistinguishable from success.
/// </para>
/// <para>
/// <b>Two different things are called a project identity, and confusing them publishes a Baseline into the
/// wrong root.</b> A Baseline is filed under LibLCM's own project GUID.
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
    private sealed record CopiedSource(ScratchFolder Folder, ProgressFileStamp[] Metadata, DateTimeOffset SavedUtc);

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
        var scratch = BaselineCapturePublisher.LendStaging(_root);
        try
        {
            var copy = new SavedProjectFileCopier()
                .CopyAsync(project.FullFwDataPath, scratch.Path, CancellationToken.None).GetAwaiter().GetResult();
            var cache = new FwDataProjectLoader().LoadScratchCache(copy.Copy);
            _copies.Add(cache, new CopiedSource(scratch, metadata, copy.SourceLastWriteUtc));
            if (sidecars?.Current(project.FullFwDataPath) == true) _loadedSidecars.Add(cache, sidecars);
            return cache;
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
    }

    // Lets the copy's folder go; a published one has already been renamed away.
    internal void Release(LcmCache cache)
    {
        if (_copies.TryGetValue(cache, out var copied)) copied.Folder.Dispose();
    }

    /// <summary>Captures the open project and publishes the result, returning what was published.</summary>
    /// <remarks>
    /// The cache must already be saved: unsaved edits would be captured as the state before them. A cache from
    /// <see cref="LoadProject"/> is closed here, because its copy cannot be renamed while the model holds it open;
    /// any other cache stays open and its saved files are copied.
    /// </remarks>
    public async Task<BaselineToken> RefreshAsync(LcmCache savedCache, ProjectLocator project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(savedCache);
        ArgumentNullException.ThrowIfNull(project);

        // Read before publishing, so a failure here cannot leave a published Baseline that nothing records.
        var observed = _copies.TryGetValue(savedCache, out var copied) ? copied : null;
        var sourceMetadata = observed?.Metadata ?? ProgressSourceIdentity.Metadata(project.FullFwDataPath);
        var summary = ProjectSummaryReader.Read(savedCache);
        var textWords = TextWordsProjectionBuilder.Build(savedCache, cancellationToken, includeCoverage: true);
        var semanticDigest = BaselineSemanticDigest.Compute(savedCache, cancellationToken);
        var projectIdentity = ProjectIdentityOf(savedCache);
        var sources = SIL.Motif.Scripture.SourceList.Read(savedCache);
        var modelPath = savedCache.ProjectId.Path;

        using var ownCopy = observed is null ? BaselineCapturePublisher.LendStaging(_root) : null;
        var stagedFwData = modelPath;
        // The caller saved the project before calling, so the file's own stamp is that save's time.
        var savedUtc = observed?.SavedUtc ?? new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero);
        if (ownCopy is null) savedCache.Dispose();
        else
            stagedFwData = (await new SavedProjectFileCopier()
                .CopyAsync(modelPath, ownCopy.Path, cancellationToken).ConfigureAwait(false)).FwDataPath;

        var source = ProgressSourceIdentity.CapturedCopy(stagedFwData, project.FullFwDataPath, sourceMetadata);
        var sourceIdentity = _loadedSidecars.TryGetValue(savedCache, out var loaded) &&
            source?.SidecarDigest == loaded.Digest ? source.Serialize() : null;
        var publication = new BaselineCapturePublisher(_baselines.Database, _root, _clock).Publish(
            project, stagedFwData, projectIdentity, semanticDigest,
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), savedUtc, textWords, cancellationToken,
            summary, sourceIdentity);
        SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(_baselines.Database, sources);
        return publication.Token;
    }

    // LibLCM's project GUID, not the locator's file-stem identity: see this type's remarks.
    private static string ProjectIdentityOf(LcmCache savedCache) =>
        savedCache.LangProject.Guid.ToString("D");
}
