using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Keeps one JSON Lines file per scope (a job id, or <c>unscoped</c> outside a job) of the <c>pangloss</c> runs Motif made,
/// under <c>&lt;worker root&gt;/pangloss-invocations</c>. A file holds at most <see cref="MaximumRecords"/> records (the newest);
/// a job's file goes when the job is purged. Recording never fails the run it describes.
/// </summary>
public static class PanGlossInvocationStore
{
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
    private static readonly AsyncLocal<bool> Suppressed = new();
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
        return MotifDataPaths.PanGlossInvocations(MachineScope.FullPath(MotifDataPaths.ResolveWorkerRoot()));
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

    /// <summary>Stops recording runs made from this async flow until the returned handle is disposed.</summary>
    public static IDisposable BeginSuppressed()
    {
        var previous = Suppressed.Value;
        Suppressed.Value = true;
        return new RestoreSuppressed(previous);
    }

    private sealed class RestoreSuppressed(bool previous) : IDisposable
    {
        public void Dispose() => Suppressed.Value = previous;
    }

    /// <summary>The scope and folder of the caller, kept for a queue lane that runs the request in another async flow.</summary>
    internal sealed class Frame(string scope, string? directory, bool suppressed = false)
    {
        /// <summary>Whether recording was suppressed when this frame was captured.</summary>
        internal bool IsSuppressed => suppressed;

        /// <summary>Appends the record under the captured scope and folder.</summary>
        public void Append(PanGlossInvocation record)
        {
            if (suppressed) return;
            AppendRange([record]);
        }

        /// <summary>Appends the records, in order, under the captured scope and folder with one read and one write of the file.</summary>
        public void AppendRange(IReadOnlyList<PanGlossInvocation> records)
        {
            if (suppressed) return;
            var (priorScope, priorDirectory, priorSuppressed) = (Ambient.Value, Relocated.Value, Suppressed.Value);
            (Ambient.Value, Relocated.Value, Suppressed.Value) = (scope, directory, suppressed);
            try { PanGlossInvocationStore.AppendRange(records); }
            finally { (Ambient.Value, Relocated.Value, Suppressed.Value) = (priorScope, priorDirectory, priorSuppressed); }
        }

        /// <summary>Counts records that were never written as dropped in the captured scope and folder, and traces <c>pangloss-invocations.batch-lost</c>.</summary>
        public void CountUnwritten(int count, string reason)
        {
            if (suppressed) return;
            var (priorScope, priorDirectory, priorSuppressed) = (Ambient.Value, Relocated.Value, Suppressed.Value);
            (Ambient.Value, Relocated.Value, Suppressed.Value) = (scope, directory, suppressed);
            try { Lost(PathOf(CurrentScope), count, reason); }
            finally { (Ambient.Value, Relocated.Value, Suppressed.Value) = (priorScope, priorDirectory, priorSuppressed); }
        }

        /// <summary>The scope and folder, so records that share both can be written together.</summary>
        internal (string Scope, string? Directory, bool Suppressed) Key => (scope, directory, suppressed);
    }

    /// <summary>Captures the caller's scope and folder.</summary>
    internal static Frame Capture() => new(CurrentScope, Relocated.Value, Suppressed.Value);

    /// <summary>The scope a run made now is filed under.</summary>
    public static string CurrentScope => Ambient.Value ?? Unscoped;

    private static string PathOf(string scope)
    {
        var safe = scope.Length is > 0 and <= 128 && scope.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !scope.StartsWith('.')
            ? scope : "h-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..32];
        return Path.Combine(Directory(), safe + Suffix);
    }

    /// <summary>Adds a record to the current scope; any I/O trouble is swallowed so the run is never failed by its own log.</summary>
    internal static void Append(PanGlossInvocation record) => AppendRange([record]);

    /// <summary>Adds records to the current scope in one write, keeping the newest <see cref="MaximumRecords"/>.</summary>
    internal static void AppendRange(IReadOnlyList<PanGlossInvocation> records)
    {
        if (Suppressed.Value) return;
        var path = string.Empty;
        try
        {
            path = PathOf(CurrentScope);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SweepStale(Path.GetDirectoryName(path)!);
            using var gate = AcquireLock(path);
            if (gate is null) { Lost(path, records.Count, "the records file stayed locked for " + LockWait.TotalSeconds + " seconds"); return; }
            var lines = File.Exists(path) ? File.ReadAllLines(path).Where(line => line.Length > 0).ToList() : [];
            foreach (var record in records) lines.Add(JsonSerializer.Serialize(record with { Sequence = 0 }, Json));
            if (lines.Count > MaximumRecords)
            {
                var over = lines.Count - MaximumRecords;
                lines.RemoveRange(0, over);
                AddDropped(path, over);
            }
            var temporary = path + "." + Guid.NewGuid().ToString("N") + TemporarySuffix;
            File.WriteAllLines(temporary, lines, new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Lost(path, records.Count, exception.GetType().Name + ": " + exception.Message);
        }
    }

    private const string DroppedSuffix = ".dropped";

    // One count per line, appended; the read sums them. A count is never rewritten, so it needs no lock of its own.
    private static void AddDropped(string path, int count)
    {
        try { File.AppendAllText(path + DroppedSuffix, count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Counts an unwritten batch as dropped and traces <c>pangloss-invocations.batch-lost</c>.</summary>
    private static void Lost(string path, int count, string reason)
    {
        if (path.Length > 0) AddDropped(path, count);
        System.Diagnostics.Trace.TraceWarning("pangloss-invocations.batch-lost: {0} record(s) for '{1}' were not written: {2}",
            count, path.Length > 0 ? Path.GetFileNameWithoutExtension(path) : "(unknown scope)", reason);
    }

    private static int ReadDropped(string path)
    {
        try
        {
            return File.Exists(path + DroppedSuffix)
                ? File.ReadLines(path + DroppedSuffix).Sum(line => int.TryParse(line, out var n) ? n : 0) : 0;
        }
        catch (IOException) { return 0; }
    }

    private const string TemporarySuffix = ".tmp";
    private static readonly TimeSpan StaleTemporary = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>Takes the OS lock beside a records file; null if not had in time.</summary>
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
        // rank is the first record not taken, so an unreadable one never repeats.
        var next = items.Count == 0 || rank >= lines.Length ? null : ResultPaging.Cursor(rank);
        return new PanGlossInvocationPage(scope, lines.Length, items, next, ReadDropped(path));
    }

    private const string OwnerSuffix = ".owner";

    /// <summary>
    /// Records <paramref name="workspaceKey"/> as the owner of a job's records that have none. A copied store carries
    /// job ids, so a copy claims the records for the project they were made for.
    /// </summary>
    internal static void Claim(string scope, string workspaceKey)
    {
        var path = PathOf(scope);
        if (File.Exists(path) && !File.Exists(path + OwnerSuffix)) File.WriteAllText(path + OwnerSuffix, workspaceKey);
    }

    /// <summary>Whether a scope's records name an owner other than <paramref name="workspaceKey"/>.</summary>
    internal static bool IsForeign(string scope, string workspaceKey)
    {
        var owner = PathOf(scope) + OwnerSuffix;
        return File.Exists(owner) && File.ReadAllText(owner) != workspaceKey;
    }

    /// <summary>Moves every record <paramref name="oldKey"/> owns to <paramref name="newKey"/>, for a moved project.</summary>
    internal static void Reown(string oldKey, string newKey)
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory())) return;
            foreach (var owner in System.IO.Directory.EnumerateFiles(Directory(), "*" + OwnerSuffix))
                if (File.ReadAllText(owner) == oldKey) File.WriteAllText(owner, newKey);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Removes a scope's records when its job is purged from the project keyed <paramref name="workspaceKey"/>,
    /// leaving records another project owns.
    /// </summary>
    public static void Remove(string scope, string workspaceKey)
    {
        try
        {
            if (IsForeign(scope, workspaceKey)) return;
            var path = PathOf(scope);
            using (AcquireLock(path)) File.Delete(path);
            File.Delete(path + DroppedSuffix);
            File.Delete(path + ".lock");
            File.Delete(path + OwnerSuffix);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
