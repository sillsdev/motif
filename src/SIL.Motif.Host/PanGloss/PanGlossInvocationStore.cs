using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Keeps one JSON Lines file per scope (a job id, or <c>unscoped</c> outside a job) of the <c>pangloss</c> runs Motif made,
/// under <c>&lt;worker root&gt;/pangloss-invocations</c>. A file holds at most <see cref="MaximumRecords"/> records (the newest);
/// a job's file goes when the job is purged. Recording never fails the run it describes.
/// </summary>
public static class PanGlossInvocationStore
{
    /// <summary>The environment variable that moves the worker root; the one <c>RunnerOptions.RootVariable</c> names.</summary>
    public const string RootVariable = "MOTIF_WORKER_ROOT";

    /// <summary>The scope of runs made outside a job, such as an Affected screen a command runs itself.</summary>
    public const string Unscoped = "unscoped";

    /// <summary>The most records one scope keeps; the oldest are dropped first.</summary>
    public const int MaximumRecords = 200;

    /// <summary>The most characters one argv item keeps.</summary>
    public const int MaximumArgumentCharacters = 1000;

    /// <summary>The most bytes of records one page carries, so the whole reply stays inside 8 KB.</summary>
    public const int PageByteBudget = 5000;

    private const string Suffix = ".jsonl";
    private static readonly AsyncLocal<string?> Ambient = new();
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    private static readonly AsyncLocal<string?> Relocated = new();

    /// <summary>Keeps this async flow's records in <paramref name="directory"/>, so a test never shares the real folder.</summary>
    internal static IDisposable RelocateForTest(string directory)
    {
        var previous = Relocated.Value;
        Relocated.Value = directory;
        return new RestoreDirectory(previous);
    }

    private sealed class RestoreDirectory(string? previous) : IDisposable
    {
        public void Dispose() => Relocated.Value = previous;
    }

    /// <summary>The folder the records live in.</summary>
    public static string Directory()
    {
        if (Relocated.Value is { } relocated) return relocated;
        var root = Environment.GetEnvironmentVariable(RootVariable) is { Length: > 0 } worker
            ? worker : Path.Combine(UserDataHome.Path, "SIL", "Motif");
        return Path.Combine(Path.GetFullPath(root), "pangloss-invocations");
    }

    /// <summary>Files every run made from this async flow under <paramref name="scope"/> until the returned handle is disposed.</summary>
    public static IDisposable BeginScope(string scope)
    {
        var previous = Ambient.Value;
        Ambient.Value = scope;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }

    /// <summary>The scope and folder of the caller, kept for a queue lane that runs the request in another async flow.</summary>
    internal sealed class Frame(string scope, string? directory)
    {
        /// <summary>Appends the record under the captured scope and folder.</summary>
        public void Append(PanGlossInvocation record)
        {
            var (priorScope, priorDirectory) = (Ambient.Value, Relocated.Value);
            (Ambient.Value, Relocated.Value) = (scope, directory);
            try { PanGlossInvocationStore.Append(record); }
            finally { (Ambient.Value, Relocated.Value) = (priorScope, priorDirectory); }
        }
    }

    /// <summary>Captures the caller's scope and folder.</summary>
    internal static Frame Capture() => new(CurrentScope, Relocated.Value);

    /// <summary>The scope a run made now is filed under.</summary>
    public static string CurrentScope => Ambient.Value ?? Unscoped;

    private static string PathOf(string scope)
    {
        var safe = scope.Length is > 0 and <= 128 && scope.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !scope.StartsWith('.')
            ? scope : "h-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..32];
        return Path.Combine(Directory(), safe + Suffix);
    }

    /// <summary>Adds a record to the current scope; any I/O trouble is swallowed so the run is never failed by its own log.</summary>
    internal static void Append(PanGlossInvocation record)
    {
        try
        {
            var path = PathOf(CurrentScope);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SweepStale(Path.GetDirectoryName(path)!);
            using var gate = AcquireLock(path);
            if (gate is null) return;
            var lines = File.Exists(path) ? File.ReadAllLines(path).Where(line => line.Length > 0).ToList() : [];
            lines.Add(JsonSerializer.Serialize(record with { Sequence = 0 }, Json));
            if (lines.Count > MaximumRecords) lines.RemoveRange(0, lines.Count - MaximumRecords);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + TemporarySuffix;
            File.WriteAllLines(temporary, lines, new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private const string TemporarySuffix = ".tmp";
    private static readonly TimeSpan StaleTemporary = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Takes the OS file lock beside a records file, so the CLI, the MCP host and the worker, which share the folder, never lose
    /// each other's records; null when it could not be had in <see cref="LockWait"/>, and the record is then skipped.
    /// </summary>
    private static FileStream? AcquireLock(string path)
    {
        var deadline = DateTime.UtcNow + LockWait;
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(10); }
            catch (IOException) { return null; }
        }
    }

    // A crash between writing and renaming leaves a temporary file no one will finish.
    private static void SweepStale(string directory)
    {
        try
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*" + TemporarySuffix))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > StaleTemporary)
                    try { File.Delete(file); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Whether the scope has a records file.</summary>
    public static bool Exists(string scope) => File.Exists(PathOf(scope));

    /// <summary>
    /// One page of a scope's records, newest first, from <paramref name="offset"/> records in, at most <paramref name="limit"/> of them
    /// and at most <see cref="PageByteBudget"/> bytes of JSON; null when the scope has none. A record's
    /// <see cref="PanGlossInvocation.Sequence"/> is its place in the file, oldest first.
    /// </summary>
    public static PanGlossInvocationPage? Read(string scope, int offset, int? limit)
    {
        var path = PathOf(scope);
        string[] lines;
        try
        {
            if (!File.Exists(path)) return null;
            lines = File.ReadAllLines(path).Where(line => line.Length > 0).ToArray();
        }
        catch (IOException) { return null; }
        var items = new List<PanGlossInvocation>();
        var bytes = 0;
        var rank = offset;
        for (; rank < lines.Length && items.Count < (limit ?? ResultPaging.MaxLimit); rank++)
        {
            var index = lines.Length - 1 - rank;
            PanGlossInvocation record;
            try { record = JsonSerializer.Deserialize<PanGlossInvocation>(lines[index], Json)! with { Sequence = index }; }
            catch (JsonException) { continue; }
            var size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(record, Json));
            if (items.Count > 0 && bytes + size > PageByteBudget) break;
            items.Add(record);
            bytes += size;
        }
        // rank is the first record this page did not take; a skipped unreadable record must not make the cursor repeat it.
        var next = items.Count == 0 || rank >= lines.Length ? null : ResultPaging.Cursor(rank);
        return new PanGlossInvocationPage(scope, lines.Length, items, next);
    }

    /// <summary>Removes a scope's records; called when its job is purged.</summary>
    public static void Remove(string scope)
    {
        try
        {
            var path = PathOf(scope);
            using (AcquireLock(path)) File.Delete(path);
            File.Delete(path + ".lock");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
