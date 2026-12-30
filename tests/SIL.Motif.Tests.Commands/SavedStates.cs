using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests;

/// <summary>
/// Saved copies of the folders a test class's one project lives in. A state is built once and copied back at
/// the same paths for each test that asks for it, because a store records the paths of what it holds.
/// </summary>
internal sealed class SavedStates : IDisposable
{
    private readonly string _saved = MachineScope.UniqueScratch("motif-saved-states-");
    private readonly Dictionary<string, (string Folder, object? Value)> _states = new(StringComparer.Ordinal);
    private readonly string[] _folders;
    private readonly string _first;

    /// <summary>Saves the folders as they are now, the state every <see cref="Restore{T}"/> builds from.</summary>
    public SavedStates(params string[] folders)
    {
        _folders = folders;
        _first = Save(null);
    }

    /// <summary>Returns to the state named, building it from the first state the first time.</summary>
    public T Restore<T>(string name, Func<T> build) where T : notnull
    {
        if (_states.TryGetValue(name, out var state))
        {
            CopyBack(state.Folder);
            return (T)state.Value!;
        }
        CopyBack(_first);
        var value = build();
        _states.Add(name, (Save(value), value));
        return value;
    }

    /// <summary>As <see cref="Restore{T}"/>, for a build that is awaited.</summary>
    public async Task<T> RestoreAsync<T>(string name, Func<Task<T>> build) where T : notnull
    {
        if (!_states.ContainsKey(name)) CopyBack(_first);
        return await ContinueAsync(name, build);
    }

    /// <summary>Returns to the state named, building it from the current state the first time.</summary>
    public async Task<T> ContinueAsync<T>(string name, Func<Task<T>> build) where T : notnull
    {
        if (_states.TryGetValue(name, out var state))
        {
            CopyBack(state.Folder);
            return (T)state.Value!;
        }
        var value = await build();
        _states.Add(name, (Save(value), value));
        return value;
    }

    private string Save(object? value)
    {
        var folder = Path.Combine(_saved, Guid.NewGuid().ToString("N"));
        CloseStores();
        for (var index = 0; index < _folders.Length; index++)
            Copy(_folders[index], Path.Combine(folder, index.ToString()));
        return folder;
    }

    private void CopyBack(string folder)
    {
        CloseStores();
        for (var index = 0; index < _folders.Length; index++)
        {
            Delete(_folders[index]);
            Copy(Path.Combine(folder, index.ToString()), _folders[index]);
        }
    }

    // A pooled SQLite connection would otherwise keep writing to a file the copy has replaced.
    private void CloseStores()
    {
        foreach (var folder in _folders)
        foreach (var store in Directory.EnumerateFiles(folder, "*motif.db", SearchOption.AllDirectories))
            StoreFiles.Quiesce(store);
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var folder in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, folder)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
        }
    }

    private static void Delete(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(folder, recursive: true);
    }

    public void Dispose()
    {
        try { Directory.Delete(_saved, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
