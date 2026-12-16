using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Host;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Scripture;

/// <summary>What one project keeps on this machine only: the Current chapter of each Source and where each Source's folder is.</summary>
/// <param name="Current">One chapter per Source id.</param>
/// <param name="SourcePaths">The folder of each Source id on this machine.</param>
public sealed record ScriptureLocalState(
    IReadOnlyDictionary<string, ChapterRef> Current,
    IReadOnlyDictionary<string, string> SourcePaths)
{
    /// <summary>A project with nothing recorded.</summary>
    public static ScriptureLocalState Empty { get; } = new(
        new Dictionary<string, ChapterRef>(), new Dictionary<string, string>());
}

/// <summary>
/// The per-user file that holds <see cref="ScriptureLocalState"/> for every project: <c>scripture-local.json</c> in
/// Motif's per-user data folder (<c>&lt;user data&gt;/SIL/Motif</c>, the folder the runner root also uses).
/// </summary>
/// <remarks>
/// It lives outside every project folder and Baseline, so it is never synced and never copied with a project. The file is
/// read whole and written whole through a temporary file that is then moved over it, so a reader sees the old file or the
/// new one, never half of either. A file that is missing or unreadable reads as empty; one that is not valid JSON is first moved aside to <c>scripture-local.json.bad</c> so the next write cannot destroy it. Each change reads the file again
/// first, so two projects in different processes do not lose each other's entries (only two writes in the very same
/// instant can, and the later wins). The project id is any stable text the caller chooses for the project.
/// </remarks>
public sealed class ScriptureLocalStore
{
    /// <summary>The environment variable that names a different file; tests set it so they never touch the real one.</summary>
    public static readonly string PathEnvironmentVariable = MotifSettings.ScriptureLocalPath.Name;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, NewLine = "\n" };
    private static readonly object Gate = new();
    private readonly string _path;

    /// <summary>Uses the file at <paramref name="path"/>.</summary>
    public ScriptureLocalStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    /// <summary>The file for this user, or the one the test variable names.</summary>
    public static ScriptureLocalStore ForInstallation()
    {
        var configured = MotifSettings.Text(MotifSettings.ScriptureLocalPath);
        return new ScriptureLocalStore(string.IsNullOrWhiteSpace(configured) ? DefaultPath : configured);
    }

    /// <summary>The per-user file's normal place.</summary>
    public static string DefaultPath
    {
        get
        {
            var data = UserDataHome.Path;
            if (string.IsNullOrWhiteSpace(data)) throw new InvalidOperationException("The per-user data directory is unavailable.");
            return Path.Combine(data, "SIL", "Motif", "scripture-local.json");
        }
    }

    /// <summary>The file this store reads and writes.</summary>
    public string FilePath => _path;

    /// <summary>
    /// The identity of this installation of Motif: the Guid in <c>installation-id</c> beside this store's file, so
    /// <c>&lt;user data&gt;/SIL/Motif/installation-id</c> for a real user. It is made the first time it is asked for and
    /// never synced or copied with a project, so each user on each computer has their own. Approvals are stored per
    /// installation (see <c>ScriptureApprovalFields</c>), and two computers writing as one installation would each
    /// overwrite the other's approvals in Send/Receive, so the file also holds a fingerprint of the computer and user
    /// (<see cref="InstallationMachine.Fingerprint"/>) and, on its third line, where the machine id came from. A file
    /// made elsewhere, as when a user profile is copied to another computer, or one with no fingerprint or no Guid, is
    /// set aside and a new identity is made; approvals stored under the old identity stay readable and are never
    /// written again. Where the system has no readable machine id the fingerprint is the host and user names only,
    /// and the third line says so: two such computers with the same names keep one identity. Two processes that make
    /// it at once agree, because the file is moved into place only when it does not exist yet.
    /// </summary>
    public Guid InstallationId()
    {
        var path = Path.Combine(Path.GetDirectoryName(_path) ?? throw new IOException("The local Scripture file has no parent directory."),
            "installation-id");
        var computer = InstallationMachine.Current;
        var machine = computer.Fingerprint;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (TryReadId(path, machine) is { } known) return known;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && TryReadId(path, machine) is null)
            {
                // Set aside, not deleted, so a person can still see which identity a copied profile carried.
                try { File.Move(path, path + "." + Guid.NewGuid().ToString("N")[..8] + ".old", overwrite: false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("D") + "\n" + MachineLine + machine + "\n" +
                    (computer.IsWeak ? "weak" : "machine-id") + "\t" + computer.SystemIdSource + "\n");
                try { File.Move(temporary, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        return TryReadId(path, machine) ?? throw new IOException($"The installation identity in {path} cannot be read or made.");
    }

    private const string MachineLine = "machine\t";

    private static Guid? TryReadId(string path, string machine)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var lines = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            return lines.Length >= 2 && Guid.TryParse(lines[0].Trim(), out var id) && id != Guid.Empty &&
                lines[1].Trim() == MachineLine + machine
                ? id : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What is recorded for the project; <see cref="ScriptureLocalState.Empty"/> when nothing is.</summary>
    public ScriptureLocalState Read(string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        lock (Gate) return ToState(Load().GetValueOrDefault(projectId));
    }

    /// <summary>
    /// Makes <paramref name="chapter"/> the Current chapter of the Source. When <paramref name="source"/> is given, a chapter
    /// the Paratext project does not hold is refused with <see cref="ArgumentException"/>. The book ID is normalized to upper case.
    /// </summary>
    public void SetCurrent(string projectId, string sourceId, ChapterRef chapter, ParatextSource? source = null)
    {
        var normalized = chapter with { Book = chapter.Book.ToUpperInvariant() };
        if (source is not null && !source.HasChapter(normalized))
            throw new ArgumentException($"The Source '{sourceId}' has no chapter {normalized}.", nameof(chapter));
        Change(projectId, sourceId, record => record.Current![sourceId] = normalized.ToString());
    }

    /// <summary>Forgets the Current chapter of the Source.</summary>
    public void ClearCurrent(string projectId, string sourceId) =>
        Change(projectId, sourceId, record => record.Current!.Remove(sourceId));

    /// <summary>Records the folder of the Source on this machine.</summary>
    public void SetSourcePath(string projectId, string sourceId, string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Change(projectId, sourceId, record => record.SourcePaths![sourceId] = folder);
    }

    /// <summary>Forgets the folder of the Source.</summary>
    public void ClearSourcePath(string projectId, string sourceId) =>
        Change(projectId, sourceId, record => record.SourcePaths!.Remove(sourceId));

    /// <summary>
    /// The folder to open for the Source: <paramref name="pluginPath"/> when the Paratext plugin supplied one (it always
    /// wins over the stored one), else the stored folder, else null.
    /// </summary>
    public string? ResolveSourcePath(string projectId, string sourceId, string? pluginPath = null)
    {
        if (!string.IsNullOrWhiteSpace(pluginPath)) return pluginPath;
        return Read(projectId).SourcePaths.GetValueOrDefault(sourceId);
    }

    /// <summary>Reads local settings without moving a corrupt file or creating storage.</summary>
    public ScriptureLocalState ReadExisting(string projectId)
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(_path)) return ScriptureLocalState.Empty;
                var document = JsonSerializer.Deserialize<FileDocument>(File.ReadAllText(_path), JsonOptions);
                return ToState(Normalize(document?.Projects).GetValueOrDefault(projectId));
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                return ScriptureLocalState.Empty;
            }
        }
    }

    private void Change(string projectId, string sourceId, Action<ProjectRecord> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        lock (Gate)
        {
            var all = Load();
            if (!all.TryGetValue(projectId, out var record)) all[projectId] = record = new ProjectRecord();
            record.Current ??= new(StringComparer.OrdinalIgnoreCase);
            record.SourcePaths ??= new(StringComparer.OrdinalIgnoreCase);
            change(record);
            if (record.Current!.Count == 0 && record.SourcePaths!.Count == 0) all.Remove(projectId);
            Save(all);
        }
    }

    private static ScriptureLocalState ToState(ProjectRecord? record)
    {
        if (record is null) return ScriptureLocalState.Empty;
        var current = new Dictionary<string, ChapterRef>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceId, text) in record.Current!)
            if (TryParseChapter(text, out var chapter)) current[sourceId] = chapter;
        return new ScriptureLocalState(current, new Dictionary<string, string>(record.SourcePaths!, StringComparer.OrdinalIgnoreCase));
    }

    private static bool TryParseChapter(string text, out ChapterRef chapter)
    {
        chapter = default;
        var parts = text.Split(' ');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var number) || number < 1) return false;
        chapter = new ChapterRef(parts[0], number);
        return true;
    }

    private Dictionary<string, ProjectRecord> Load()
    {
        try
        {
            if (!File.Exists(_path)) return [];
            var document = JsonSerializer.Deserialize<FileDocument>(File.ReadAllText(_path), JsonOptions);
            return Normalize(document?.Projects);
        }
        catch (JsonException)
        {
            SetAsideCorruptFile();
            return [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return [];
        }
    }

    // A file that parses but holds nulls reads as empty; source ids match ignoring case, like the Source list.
    private static Dictionary<string, ProjectRecord> Normalize(Dictionary<string, ProjectRecord?>? projects)
    {
        var result = new Dictionary<string, ProjectRecord>();
        foreach (var (projectId, record) in projects ?? [])
        {
            if (record is null) continue;
            result[projectId] = new ProjectRecord
            {
                Current = new Dictionary<string, string>(
                    (record.Current ?? []).Where(pair => pair.Value is not null), StringComparer.OrdinalIgnoreCase),
                SourcePaths = new Dictionary<string, string>(
                    (record.SourcePaths ?? []).Where(pair => pair.Value is not null), StringComparer.OrdinalIgnoreCase),
            };
        }
        return result;
    }

    // The next write would replace the damaged file, so keep it beside the real one for the person to recover.
    private void SetAsideCorruptFile()
    {
        try
        {
            File.Move(_path, _path + ".bad", overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Save(Dictionary<string, ProjectRecord> projects)
    {
        var directory = Path.GetDirectoryName(_path) ?? throw new IOException("The local Scripture file has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".scripture-local-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new FileDocument { Projects = projects.ToDictionary(pair => pair.Key, pair => (ProjectRecord?)pair.Value) }, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed class FileDocument
    {
        [JsonPropertyName("projects")]
        public Dictionary<string, ProjectRecord?> Projects { get; set; } = [];
    }

    private sealed class ProjectRecord
    {
        [JsonPropertyName("current")]
        public Dictionary<string, string>? Current { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("sourcePaths")]
        public Dictionary<string, string>? SourcePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
