using SIL.LCModel;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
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
    private readonly DryRunScratch _scratch;

    private ProposedProject(ScratchFolder folder, FwDataProjectLoader loader, DryRunScratch scratch, string fwDataPath)
    {
        _folder = folder;
        _loader = loader;
        _scratch = scratch;
        FwDataPath = fwDataPath;
    }

    /// <summary>The copy's project file, which the parser reads.</summary>
    internal string FwDataPath { get; }

    /// <summary>The folder holding <see cref="FwDataPath"/>.</summary>
    internal string RootDirectory => Path.GetDirectoryName(FwDataPath)!;

    /// <summary>The opened copy.</summary>
    internal LcmCache Cache => _scratch.PeekCache();

    /// <summary>Where a reader of the closed copy stages its link: in memory when the copy is, and deleted with it.</summary>
    internal string LinkStagingRoot => Path.Combine(_folder.Path, "links");

    /// <summary>A folder beside the copy, deleted with it, for the files a parser run exchanges.</summary>
    internal string NewWorkDirectory() => Path.Combine(_folder.Path, "work-" + Guid.NewGuid().ToString("N"));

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
            return new ProposedProject(folder, loader, scratch, MachineScope.FullPath(cache.ProjectId.Path));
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
        var run = ProposalDryRunner.Run(_scratch, plan, cancellationToken: cancellationToken);
        _loader.Save(Cache);
        // The save's backup doubles what the copy holds in memory and nothing reads it.
        File.Delete(Path.ChangeExtension(FwDataPath, ".bak"));
        return run;
    }

    /// <summary>Releases the opened copy and keeps its files, for a caller that only reads them from here on.</summary>
    internal void Close() => _scratch.Dispose();

    /// <inheritdoc />
    public void Dispose()
    {
        _scratch.Dispose();
        _folder.Dispose();
    }
}
