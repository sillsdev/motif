using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests;

/// <summary>A cached value that names folders of its own, to be saved and put back with its state.</summary>
internal interface IKeepsFolders
{
    IReadOnlyList<string> Folders { get; }
}

/// <summary>
/// Saved copies of the folders a test class's one project lives in, and of any folder a cached value names with
/// <see cref="IKeepsFolders"/>. A state is built once and copied back at the same paths for each test that asks
/// for it, because a store records the paths of what it holds. Nothing else is put back: process memory and files
/// elsewhere carry over from test to test.
/// </summary>
internal sealed class SavedStates : IDisposable
{
    private readonly string _saved = MachineScope.UniqueScratch("motif-saved-states-");
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly string[] _folders;
    private readonly string _first;
    private Dictionary<string, (long Length, DateTime Written)> _asSaved = [];

    private sealed record State(string Saved, object? Value, IReadOnlyList<string> OwnFolders);

    /// <summary>Saves the folders as they are now, the state every <see cref="Restore{T}"/> builds from.</summary>
    public SavedStates(params string[] folders)
    {
        _folders = folders;
        _first = Save(null).Saved;
    }

    /// <summary>
    /// Returns to the state named, building it from the first state the first time. Anything changed in the
    /// folders before this call is dropped.
    /// </summary>
    public T Restore<T>(string name, Func<T> build) where T : notnull
    {
        if (_states.TryGetValue(name, out var state))
        {
            CopyBack(state);
            return (T)state.Value!;
        }
        CopyBackFirst();
        var value = build();
        _states.Add(name, Save(value));
        return value;
    }

    /// <summary>As <see cref="Restore{T}"/>, for a build that is awaited.</summary>
    public async Task<T> RestoreAsync<T>(string name, Func<Task<T>> build) where T : notnull
    {
        if (_states.TryGetValue(name, out var state))
        {
            CopyBack(state);
            return (T)state.Value!;
        }
        CopyBackFirst();
        var value = await build();
        _states.Add(name, Save(value));
        return value;
    }

    /// <summary>
    /// Returns to the state named, building it from the current state the first time. Throws when a file in the
    /// folders changed since they were last restored or saved: a cache hit would drop that change, and a build
    /// would hand it to every later test that asks for the same name.
    /// </summary>
    public async Task<T> ContinueAsync<T>(string name, Func<Task<T>> build) where T : notnull
    {
        ThrowIfChanged(name);
        if (_states.TryGetValue(name, out var state))
        {
            CopyBack(state);
            return (T)state.Value!;
        }
        var value = await build();
        _states.Add(name, Save(value));
        return value;
    }

    /// <summary>As <see cref="ContinueAsync{T}"/>, for a build that is not awaited.</summary>
    public T Continue<T>(string name, Func<T> build) where T : notnull
    {
        ThrowIfChanged(name);
        if (_states.TryGetValue(name, out var state))
        {
            CopyBack(state);
            return (T)state.Value!;
        }
        var value = build();
        _states.Add(name, Save(value));
        return value;
    }

    private void ThrowIfChanged(string name)
    {
        var changed = Files().Except(_asSaved).Select(file => file.Key)
            .Concat(_asSaved.Keys.Except(Files().Keys)).Distinct().ToArray();
        if (changed.Length > 0)
            throw new InvalidOperationException($"Cannot use the cached state '{name}': the test changed the project " +
                "since it was restored. Ask for it before changing anything, or build the result without the cache. " +
                "Changed: " + string.Join(", ", changed));
    }

    private State Save(object? value)
    {
        var saved = Path.Combine(_saved, Guid.NewGuid().ToString("N"));
        var own = value is IKeepsFolders keeps ? keeps.Folders.Where(Directory.Exists).ToArray() : [];
        CloseStores();
        for (var index = 0; index < _folders.Length; index++)
            Copy(_folders[index], Path.Combine(saved, index.ToString()));
        for (var index = 0; index < own.Length; index++)
            Copy(own[index], Path.Combine(saved, "own" + index));
        _asSaved = Files();
        return new State(saved, value, own);
    }

    private void CopyBackFirst() => CopyBack(new State(_first, null, []));

    private void CopyBack(State state)
    {
        CloseStores();
        for (var index = 0; index < _folders.Length; index++)
            Replace(_folders[index], Path.Combine(state.Saved, index.ToString()));
        for (var index = 0; index < state.OwnFolders.Count; index++)
            Replace(state.OwnFolders[index], Path.Combine(state.Saved, "own" + index));
        _asSaved = Files();
    }

    // The lock file belongs to whoever has the project open, and SQLite rewrites its shared-memory index on a read.
    private Dictionary<string, (long Length, DateTime Written)> Files() => _folders
        .Where(Directory.Exists)
        .SelectMany(folder => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
        .Where(file => !file.Name.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) &&
            !file.Name.EndsWith("-shm", StringComparison.Ordinal))
        .ToDictionary(file => file.FullName, file => (file.Length, file.LastWriteTimeUtc), StringComparer.Ordinal);

    // A pooled SQLite connection would otherwise keep writing to a file the copy has replaced.
    private void CloseStores()
    {
        // A folder a failed restore already removed is skipped, so that restore's own error is the one reported.
        foreach (var folder in _folders.Where(Directory.Exists))
        foreach (var store in Directory.EnumerateFiles(folder, "*motif.db", SearchOption.AllDirectories))
            StoreFiles.Quiesce(store);
    }

    private static void Replace(string folder, string saved)
    {
        // Windows keeps a file locked briefly after a parser process exits or a scanner reads it.
        if (!Wait.For(() => TryDelete(folder), TimeSpan.FromSeconds(10))) Delete(folder);
        Copy(saved, folder);
    }

    private static bool TryDelete(string folder)
    {
        try { Delete(folder); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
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
