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
    private string? _directory;
    private SavedProjectFilesCopy? _copy;
    private LcmCache? _cache;
    private ExceptionDispatchInfo? _failure;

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
        _directory = Path.Combine(ProjectReadCache.ScratchRoot ?? MachineScope.Scratch("SIL.Motif.ProjectRead"),
            Guid.NewGuid().ToString("N"));
        try
        {
            try
            {
                _copy = new SavedProjectFileCopier().CopyAsync(project.FullFwDataPath, _directory,
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (SavedProjectChangedException)
            {
                throw new ProjectSavingException();
            }
            try
            {
                _cache = new FwDataProjectLoader().LoadScratchCache(_copy.FwDataPath);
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
        if (_directory is null) return;
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
