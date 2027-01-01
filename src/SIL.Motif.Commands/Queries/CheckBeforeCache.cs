using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Bounded, fail-closed advisory cache of before-side <c>check</c> parses carrying <see cref="ParseWordEvidence"/>,
/// <c>ParserWork</c>, and <c>ElapsedMs</c> without altering <c>RealizesParseIndex</c> (<c>*.v11.gz</c>).
/// Never written to the Assessment store and never used when <c>HC_RSL</c> is set.
/// </summary>
internal static class CheckBeforeCache
{
    internal const string Header = "motif-check-before/v1";
    internal const string FileSuffix = ".v1.gz";
    internal const long KeepBytes = 64L * 1024 * 1024;
    internal const int KeepFiles = 64;

    /// <summary>Overrides the cache root directory in tests.</summary>
    internal static readonly TestHook<string?> TestRoot = new();

    /// <summary>Overrides grammar digest resolution in tests that use fake invokers.</summary>
    internal static readonly TestHook<Func<string, string?>?> TestGrammarDigest = new();

    /// <summary>Overrides parser identity resolution in tests that use fake invokers without a real parser binary.</summary>
    internal static readonly TestHook<Func<string, string, (string ParserKey, string Version)>?> TestParserIdentity = new();

    /// <summary>A single cached before-side word answer.</summary>
    internal sealed record Entry(
        string Word,
        ParseWordEvidence Evidence,
        long? ParserWork,
        int? ElapsedMs,
        int? TimeoutMs,
        long? SecondPassWork,
        int? SecondPassTimeoutMs);

    /// <summary>Resolved fail-closed cache key for a single grammar, parser, work limit, and casing.</summary>
    internal sealed record ResolvedKey(
        string Path,
        int? TimeoutMs,
        long? SecondPassWork,
        int? SecondPassTimeoutMs);

    private static string CacheRoot => TestRoot.Value ?? MotifDataPaths.CheckBeforeCache;

    /// <summary>
    /// Computes the cache key for the before-side grammar, or returns null (fail closed) when <c>HC_RSL</c> is set,
    /// the parser executable cannot be digested, the parser version is unavailable, or the grammar digest is not a whole read.
    /// </summary>
    internal static ResolvedKey? TryResolveKey(
        string projectPath,
        string sourcePath,
        string parserPath,
        TrialLimits limits,
        LowercasePass casing,
        CancellationToken cancellationToken)
    {
        if (PanGlossIndexBuilder.HasParseSettingEnvironment()) return null;

        string parserKey;
        string parserVersion;
        if (TestParserIdentity.Value is { } testIdentity)
        {
            (parserKey, parserVersion) = testIdentity(projectPath, parserPath);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(parserPath) || !File.Exists(parserPath)) return null;
            try
            {
                parserKey = ListedStemGuesses.ParserKeyFor(projectPath, parserPath);
                parserVersion = ParserExecutableIdentity.CheckVersion(parserPath, fresh: true).Version;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AssessorUnavailableException)
            {
                return null;
            }
        }
        if (string.IsNullOrWhiteSpace(parserKey) || string.IsNullOrWhiteSpace(parserVersion) || parserVersion == "unavailable")
            return null;

        string? grammarDigest;
        if (TestGrammarDigest.Value is { } testDigest)
        {
            grammarDigest = testDigest(sourcePath);
        }
        else
        {
            grammarDigest = ResolveGrammarDigest(sourcePath, parserPath, cancellationToken);
        }
        if (string.IsNullOrWhiteSpace(grammarDigest)) return null;

        var exportFormat = GrammarExportFormats.ForPath(sourcePath)?.ToString() ?? "unknown";
        var firstWork = limits.PerWordParserWorkLimit.ToWorkCapArgument();
        var secondWork = limits.SecondPass?.PerWordParserWorkLimit.ToWorkCapArgument() ?? "none";
        var secondTimeoutMs = Milliseconds(limits.SecondPass?.PerWordLimit);
        var secondTimeout = secondTimeoutMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none";
        var culture = casing.CasingLocale ?? "inv";
        var payload = string.Join('\n',
            "v1",
            grammarDigest,
            parserKey,
            parserVersion,
            exportFormat,
            firstWork,
            secondWork,
            secondTimeout,
            culture);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var path = Path.Combine(CacheRoot, hash[..32] + FileSuffix);
        return new ResolvedKey(
            path,
            Milliseconds(limits.PerWordLimit),
            limits.SecondPass?.PerWordParserWorkLimit.Work,
            secondTimeoutMs);
    }

    internal static string? ResolveGrammarDigest(
        string sourcePath,
        string parserPath,
        CancellationToken cancellationToken,
        Func<string, (string Digest, bool Whole)>? readDigest = null,
        string? memoRootOverride = null)
    {
        try
        {
            var memoRoot = memoRootOverride ?? RealizesParseIndexCache.DefaultRoot;
            var parserDigest = BatchInvocationEvidence.DigestFile(parserPath);
            var identity = GrammarDigestMemo.IdentityOf(sourcePath, () => parserDigest, new Dictionary<string, string>());
            if (identity is not null && GrammarDigestMemo.Read(memoRoot, identity) is { } remembered)
                return remembered;

            var stamp = GrammarDigestMemo.StampOf(sourcePath);
            var (digest, whole) = readDigest is not null
                ? readDigest(sourcePath)
                : PanGlossIndexBuilder.ReadGrammarDigest(
                    parserPath, sourcePath, "check-before-digest", cancellationToken);
            if (!whole) return null;
            if (identity is null ||
                identity != GrammarDigestMemo.IdentityOf(sourcePath, () => parserDigest, new Dictionary<string, string>()) ||
                stamp != GrammarDigestMemo.StampOf(sourcePath))
                return null;
            GrammarDigestMemo.Write(memoRoot, identity, digest);
            return digest;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or RealizesIndexException)
        {
            return null;
        }
    }

    /// <summary>True only for deterministic outcomes safe to reuse across advisory <c>check</c> runs.</summary>
    internal static bool IsDeterministic(ParseWordEvidence evidence) =>
        evidence.Refusal is null &&
        evidence.Unavailable.Count == 0 &&
        !evidence.TimedOut &&
        !evidence.MemoryCapped;

    /// <summary>Reads reusable entries for <paramref name="wanted"/> forms; returns an empty dictionary on any miss or error.</summary>
    internal static Dictionary<string, Entry> Read(ResolvedKey key, IReadOnlyCollection<string> wanted)
    {
        var found = new Dictionary<string, Entry>(StringComparer.Ordinal);
        if (wanted.Count == 0 || !File.Exists(key.Path)) return found;
        var wantedSet = wanted as HashSet<string> ?? wanted.ToHashSet(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(key.Path);
            using var zip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(zip, Encoding.UTF8);
            if (reader.ReadLine() != Header) return found;
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                var entry = JsonSerializer.Deserialize<Entry>(line, MotifJson.CreateOptions());
                if (entry is null || !wantedSet.Contains(entry.Word)) continue;
                if (!IsDeterministic(entry.Evidence)) continue;
                if (!ParserTimeLimitRule.WordFits(entry.TimeoutMs, key.TimeoutMs, entry.ElapsedMs)) continue;
                if (ParserTimeLimitRule.Shortens(entry.SecondPassTimeoutMs, key.SecondPassTimeoutMs)) continue;
                if (entry.Evidence.Capped && !entry.Evidence.DepthCapped && entry.SecondPassWork != key.SecondPassWork)
                    continue;
                found[entry.Word] = entry;
            }
            try { File.SetLastWriteTimeUtc(key.Path, DateTime.UtcNow); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, Entry>(StringComparer.Ordinal);
        }
        return found;
    }

    /// <summary>Atomically merges deterministic before-side entries into the cache file and prunes old entries.</summary>
    internal static void Write(ResolvedKey key, IReadOnlyCollection<Entry> fresh)
    {
        var deterministic = fresh.Where(entry => IsDeterministic(entry.Evidence)).ToArray();
        if (deterministic.Length == 0) return;

        var merged = ReadAll(key.Path);
        foreach (var entry in deterministic)
            merged[entry.Word] = entry;

        var directory = Path.GetDirectoryName(key.Path)!;
        var temp = key.Path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = File.Create(temp))
            using (var zip = new GZipStream(stream, CompressionLevel.Fastest))
            using (var writer = new StreamWriter(zip, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.WriteLine(Header);
                foreach (var entry in merged.Values)
                    writer.WriteLine(JsonSerializer.Serialize(entry, MotifJson.CreateOptions()));
            }
            File.Move(temp, key.Path, overwrite: true);
            Prune(directory, key.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); }
            catch (Exception left) when (left is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Dictionary<string, Entry> ReadAll(string path)
    {
        var all = new Dictionary<string, Entry>(StringComparer.Ordinal);
        if (!File.Exists(path)) return all;
        try
        {
            using var stream = File.OpenRead(path);
            using var zip = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(zip, Encoding.UTF8);
            if (reader.ReadLine() != Header) return all;
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0) continue;
                var entry = JsonSerializer.Deserialize<Entry>(line, MotifJson.CreateOptions());
                if (entry is not null && IsDeterministic(entry.Evidence))
                    all[entry.Word] = entry;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, Entry>(StringComparer.Ordinal);
        }
        return all;
    }

    internal static void Prune(string directory, string written, long keepBytes = KeepBytes, int keepFiles = KeepFiles)
    {
        try
        {
            var files = new DirectoryInfo(directory).EnumerateFiles("*" + FileSuffix).ToList();
            var kept = files.Where(file => HostPaths.Comparer.Equals(file.FullName, written)).ToList();
            var bytes = kept.Sum(file => file.Length);
            var count = kept.Count;
            foreach (var other in files.Where(file => !HostPaths.Comparer.Equals(file.FullName, written)).OrderByDescending(file => file.LastWriteTimeUtc))
            {
                if (count < keepFiles && bytes + other.Length <= keepBytes)
                {
                    count++;
                    bytes += other.Length;
                }
                else
                {
                    try { other.Delete(); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static int? Milliseconds(TimeSpan? limit) => limit is { } value ? (int)value.TotalMilliseconds : null;
}
