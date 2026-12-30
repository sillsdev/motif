using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.HumanJudgments;

namespace SIL.Motif.Host.Parsimony;

/// <summary>
/// Bounded, zero-schema-change cache of derived <see cref="ParsimonySummary"/> results keyed on the exact
/// project source digest (`.fwdata` plus sibling LDML files), parser identity, schema/measure versions,
/// automatic flag, judgments, limits, and known finding ids. Keeps no <c>grammar-facts.sqlite</c> files on disk.
/// </summary>
public sealed class ParsimonySummaryCache
{
    private const int MemoryCapacity = 64;
    private const int DiskCapacity = 32;
    private const int SourceDigestCapacity = 64;

    private static readonly JsonSerializerOptions Options = MotifJson.CreateOptions();

    private readonly string? _directory;
    private readonly Func<string, string?> _parserKey;
    private readonly Func<string, string> _sourceDigest;
    private readonly ConcurrentDictionary<string, ParsimonySummary> _memory = new(StringComparer.Ordinal);
    private readonly Queue<string> _memoryOrder = new();
    private readonly Dictionary<string, string> _sourceDigests = new(StringComparer.Ordinal);
    private readonly Queue<string> _sourceOrder = new();
    private readonly object _gate = new();

    /// <summary>Creates a summary cache backed by memory and, when <paramref name="directory"/> is given, small JSON files.</summary>
    public ParsimonySummaryCache(string? directory = null, Func<string, string?>? parserKey = null,
        Func<string, string>? sourceDigest = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory) ? null : MachineScope.FullPath(directory);
        _parserKey = parserKey ?? ParserIdentity.KeyOf;
        _sourceDigest = sourceDigest ?? BatchInvocationEvidence.DigestSource;
    }

    /// <summary>Computes the exact cache key for <paramref name="request"/>, or null when it cannot be keyed safely.</summary>
    public string? TryKey(ParsimonySummaryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ParserPath)) return null;
        var parserKey = _parserKey(request.ParserPath);
        if (string.IsNullOrWhiteSpace(parserKey)) return null;
        string sourceDigest;
        try { sourceDigest = ReadSourceDigest(request.FwDataPath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        return ComputeKey(sourceDigest, parserKey, request.Automatic, request.Judgments, request.Limits, request.Known);
    }

    /// <summary>Returns the cached summary for <paramref name="key"/>, or null on miss or unreadable entry.</summary>
    public ParsimonySummary? TryGet(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (_memory.TryGetValue(key, out var hit)) return hit;
        if (_directory is null) return null;
        var path = PathFor(key);
        try
        {
            if (!File.Exists(path)) return null;
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path), Options);
            if (stored is null || stored.Key != key) return null;
            Remember(key, stored.Summary);
            return stored.Summary;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Stores <paramref name="summary"/> under <paramref name="key"/>; write failures cost only the next run.</summary>
    public void Put(string key, ParsimonySummary summary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(summary);
        Remember(key, summary);
        if (_directory is null) return;
        try
        {
            Directory.CreateDirectory(_directory);
            var target = PathFor(key);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Stored(key, summary), Options));
            File.Move(temp, target, overwrite: true);
            PruneDisk();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A cache write failure costs only the next run.
        }
    }

    internal static string ComputeKey(string sourceDigest, string parserKey, bool automatic,
        HumanJudgmentLineageProjection judgments, IReadOnlyDictionary<string, ParsimonyWarningLimit>? limits,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? known)
    {
        var material = JsonSerializer.Serialize(new
        {
            version = 1,
            sourceDigest,
            parserKey,
            factsSchemaVersion = PanGlossInterfaceVersions.FactsSchemaVersion,
            evidenceSchemaVersion = EvidenceSchema.Version,
            measureSetVersion = MeasureCatalog.MeasureSetVersion,
            factsLight = true,
            automatic,
            judgments = new
            {
                judgments.ProjectId,
                judgments.Capability,
                judgments.SnapshotDigest,
                judgments.Digest,
            },
            limits = limits is null
                ? null
                : limits.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new { measureId = pair.Key, pair.Value.Count, pair.Value.Percent }),
            known = known is null
                ? null
                : known.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new
                    {
                        measureId = pair.Key,
                        ids = pair.Value.OrderBy(id => id, StringComparer.Ordinal),
                    }),
        }, Options);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private string ReadSourceDigest(string fwDataPath)
    {
        var info = new FileInfo(MachineScope.FullPath(fwDataPath));
        if (!info.Exists) throw new FileNotFoundException("The project file to digest does not exist.", info.FullName);
        var stamp = new StringBuilder()
            .Append(info.FullName).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
        var store = Path.Combine(info.DirectoryName!, "WritingSystemStore");
        if (Directory.Exists(store))
        {
            foreach (var file in Directory.EnumerateFiles(store, "*.ldml", SearchOption.TopDirectoryOnly)
                         .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal))
            {
                var ldml = new FileInfo(file);
                stamp.Append('|').Append(ldml.Name).Append(':').Append(ldml.Length).Append(':')
                    .Append(ldml.LastWriteTimeUtc.Ticks);
            }
        }
        var stampKey = stamp.ToString();
        lock (_gate)
            if (_sourceDigests.TryGetValue(stampKey, out var cached)) return cached;
        var digest = _sourceDigest(info.FullName);
        lock (_gate)
        {
            if (_sourceDigests.TryAdd(stampKey, digest))
            {
                _sourceOrder.Enqueue(stampKey);
                while (_sourceDigests.Count > SourceDigestCapacity) _sourceDigests.Remove(_sourceOrder.Dequeue());
            }
        }
        return digest;
    }

    private void Remember(string key, ParsimonySummary summary)
    {
        lock (_gate)
        {
            if (_memory.TryAdd(key, summary))
            {
                _memoryOrder.Enqueue(key);
                while (_memory.Count > MemoryCapacity && _memoryOrder.TryDequeue(out var oldest))
                    _memory.TryRemove(oldest, out _);
            }
            else
            {
                _memory[key] = summary;
            }
        }
    }

    private string PathFor(string key) => Path.Combine(_directory!, key + ".json");

    private void PruneDisk()
    {
        var files = new DirectoryInfo(_directory!).GetFiles("*.json");
        if (files.Length <= DiskCapacity) return;
        foreach (var stale in files.OrderByDescending(file => file.LastWriteTimeUtc).Skip(DiskCapacity))
        {
            try { stale.Delete(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record Stored(string Key, ParsimonySummary Summary);
}
