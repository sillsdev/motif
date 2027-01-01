using SIL.Motif.Host;
using System.Runtime.ExceptionServices;
using SIL.LCModel;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;

namespace SIL.Motif.Commands;

/// <summary>One private scratch copy of a saved project, opened on first read and shared by every read until disposed, so a command loads the project once.</summary>
internal sealed class SavedProjectRead(ProjectLocator project) : IDisposable
{
    private ScratchFolder? _scratch;
    private SavedProjectFilesCopy? _copy;
    private LcmCache? _cache;
    private ExceptionDispatchInfo? _failure;

    /// <summary>True once the private scratch copy has actually been opened.</summary>
    internal bool IsOpen => _cache is not null;

    /// <summary>Runs <paramref name="action"/> on the copy; an open that failed once fails again without a second attempt.</summary>
    internal T Read<T>(Func<SavedProjectFilesCopy, LcmCache, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _failure?.Throw();
        if (_cache is null) Open();
        return action(_copy!, _cache!);
    }

    private void Open()
    {
        try
        {
            _scratch = ScratchCopies.Lend("project-read", project.FullFwDataPath);
            try
            {
                _copy = new SavedProjectFileCopier().CopyAsync(project.FullFwDataPath, _scratch.Path,
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (SavedProjectChangedException)
            {
                throw new ProjectSavingException();
            }
            try
            {
                _cache = new FwDataProjectLoader().LoadScratchCache(_copy.Copy);
                SIL.Motif.Worker.Store.RepositoryReadCounters.SavedProjectRead();
                SIL.Motif.Host.Baselines.BaselineReadCache.LoadedForTests.Value?.Invoke();
            }
            catch (SIL.Motif.Projection.ProjectWritingSystemsUnavailableException exception)
            {
                // The copy is deleted on dispose, so the remedy names the project it was made from.
                throw exception.ForProject(project.FullFwDataPath);
            }
        }
        catch (Exception exception)
        {
            _failure = ExceptionDispatchInfo.Capture(exception);
            throw;
        }
    }

    public void Dispose()
    {
        _cache?.Dispose();
        _cache = null;
        _scratch?.Dispose();
    }
}
