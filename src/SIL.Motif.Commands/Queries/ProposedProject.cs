using SIL.LCModel;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// A private copy of a project, opened once, that a Proposal is applied to and the parser reads. On Linux it lives in
/// memory where there is room, otherwise in the temporary folder, and it is deleted with this object. Only the files
/// LibLCM and the parser read are copied: the project file, its writing systems and its shared settings, never linked
/// media.
/// </summary>
/// <remarks>
/// Until <see cref="Apply"/> the file and <see cref="Cache"/> are the project as it was, so one copy serves both sides
/// of a comparison. Nothing here is an approval of anything: the copy is never the project.
/// </remarks>
internal sealed class ProposedProject : IDisposable
{
    // The file, the temporary copy a save renames over it, and the backup LibLCM leaves beside it.
    private const int BytesPerProjectByte = 3;

    private readonly ScratchFolder _folder;
    private readonly FwDataProjectLoader _loader;
    private readonly PrivateProjectCopy _copy;
    private readonly string _source;
    private DryRunScratch? _scratch;

    private ProposedProject(ScratchFolder folder, FwDataProjectLoader loader, DryRunScratch scratch, PrivateProjectCopy copy,
        string source)
    {
        _folder = folder;
        _loader = loader;
        _scratch = scratch;
        _copy = copy;
        _source = source;
        // A load resolves links in the path, and the parser is given the same spelling.
        FwDataPath = MachineScope.FullPath(scratch.PeekCache().ProjectId.Path);
    }

    /// <summary>The copy's project file, which the parser reads.</summary>
    internal string FwDataPath { get; }

    /// <summary>The folder holding <see cref="FwDataPath"/>.</summary>
    internal string RootDirectory => Path.GetDirectoryName(FwDataPath)!;

    /// <summary>Whether the scratch cache is currently open in memory.</summary>
    internal bool IsOpen => _scratch is not null;

    /// <summary>
    /// The opened copy, loaded again from its saved file after <see cref="Close"/>. Objects read before the close
    /// belong to the closed load and must be read again.
    /// </summary>
    internal LcmCache Cache => Scratch.PeekCache();

    private DryRunScratch Scratch => _scratch ??= DryRunScratch.Adopt(
        new ScratchCacheFactory(_loader).OpenPrivateCopy(_copy, _source),
        "a private copy of " + Path.GetFileName(_source));

    /// <summary>Where a reader of the closed copy stages its link: in memory when the copy is, and deleted with it.</summary>
    internal string LinkStagingRoot => Path.Combine(_folder.Path, "links");

    /// <summary>A folder beside the copy, deleted with it, for the files a parser run exchanges.</summary>
    internal string NewWorkDirectory() => Path.Combine(_folder.Path, "work-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Saves a private copy of the pre-apply project file and sidecars into a scratch folder that the caller disposes,
    /// so before-side reads after <see cref="Apply"/> never touch the live project file.
    /// </summary>
    internal BeforeSnapshot CopyBefore(CancellationToken cancellationToken)
    {
        var source = new FileInfo(FwDataPath);
        var folder = RamScratch.TryLend("proposed-before", source.Length * 2) ??
            ScratchCopies.Lend("proposed-before");
        try
        {
            var destination = Path.Combine(folder.Path, Path.GetFileNameWithoutExtension(source.Name));
            var copy = new SavedProjectFileCopier().CopyAsync(FwDataPath, destination, cancellationToken)
                .GetAwaiter().GetResult();
            return new BeforeSnapshot(folder, copy.Copy.FwDataPath);
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    internal sealed class BeforeSnapshot(ScratchFolder folder, string fwDataPath) : IDisposable
    {
        internal string FwDataPath { get; } = fwDataPath;

        public void Dispose() => folder.Dispose();
    }

    /// <summary>Copies <paramref name="sourceFwDataPath"/> and opens the copy.</summary>
    internal static ProposedProject Open(string sourceFwDataPath, CancellationToken cancellationToken)
    {
        var source = new FileInfo(MachineScope.FullPath(sourceFwDataPath));
        var folder = RamScratch.TryLend("proposed-project", source.Length * BytesPerProjectByte) ??
            ScratchCopies.Lend("proposed-project");
        LcmCache? cache = null;
        try
        {
            var destination = Path.Combine(folder.Path, Path.GetFileNameWithoutExtension(source.Name));
            var copy = new SavedProjectFileCopier().CopyAsync(source.FullName, destination, cancellationToken)
                .GetAwaiter().GetResult();
            var loader = new FwDataProjectLoader();
            cache = new ScratchCacheFactory(loader).OpenPrivateCopy(copy.Copy, source.FullName);
            var scratch = DryRunScratch.Adopt(cache, "a private copy of " + source.Name);
            return new ProposedProject(folder, loader, scratch, copy.Copy, source.FullName);
        }
        catch
        {
            cache?.Dispose();
            folder.Dispose();
            throw;
        }
    }

    /// <summary>Applies the Proposal after whatever prerequisites the copy has not had, and saves the copy.</summary>
    /// <returns>What the run recorded of the change.</returns>
    internal SIL.Motif.Model.DryRun.DryRun Apply(Contract.Model.Proposal proposal, IReadOnlyList<Worker.Jobs.FrozenProposalRevision> prerequisites,
        CancellationToken cancellationToken)
    {
        var applied = ProjectAppliedLog.ReadAll(Cache).Select(entry => entry.ProposalId).ToArray();
        var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
            prerequisites.Select(item => item.Validate()).ToArray(), applied);
        var run = ProposalDryRunner.Run(Scratch, plan, cancellationToken: cancellationToken);
        _loader.Save(Cache);
        // The save's backup doubles what the copy holds in memory and nothing reads it.
        File.Delete(Path.ChangeExtension(FwDataPath, ".bak"));
        return run;
    }

    /// <summary>Releases the opened copy and keeps its files, for a caller that only reads them from here on.</summary>
    internal void Close()
    {
        _scratch?.Dispose();
        _scratch = null;
    }

    /// <summary>
    /// Runs a parser job over the copy, closing the copy first if the job has to wait for a parser slot: the wait has
    /// no known end, and the parser reads the file, not the loaded project. A job that starts at once costs no load.
    /// </summary>
    internal PanGlossOutcome RunParser(Func<Task<PanGlossOutcome>> job)
    {
        using var waiting = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        // The observer holds the queue until the close is done, so the queue's compaction comes after it.
        using var observed = PanGlossSlotWait.ObserveAdmissionWaits(isWaiting =>
        {
            if (!isWaiting) return;
            waiting.Set();
            closed.Wait();
        });
        // Off this thread, so the thread that loaded the project is free to close it.
        var run = Task.Run(job);
        try
        {
            if (WaitHandle.WaitAny([((IAsyncResult)run).AsyncWaitHandle, waiting.WaitHandle]) == 1) Close();
        }
        finally { closed.Set(); }
        return run.GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Close();
        _folder.Dispose();
    }
}
