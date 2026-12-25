using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Remembers the grammar digest of a project source, one tiny file per source beside the parse indexes, so an unchanged project is keyed
/// and parsed without asking <c>pangloss import --digest</c>. An entry that cannot be read is a missing one.
/// </summary>
internal static partial class GrammarDigestMemo
{
    /// <summary>The file suffix of an entry; the index cache sweeps these by last use.</summary>
    internal const string Extension = ".grammar-digest";

    /// <summary>
    /// Names everything the grammar digest depends on: the bytes of the project and of its <c>WritingSystemStore/*.ldml</c>,
    /// whether it is a backup, the parser's bytes, the parser settings and the digest rule the parser follows. Null when the source cannot be read.
    /// </summary>
    public static string? IdentityOf(string projectPath, Func<string> parserDigest, IReadOnlyDictionary<string, string> settings)
    {
        try
        {
            string[] parts =
            [
                "digest " + PanGlossInterfaceVersions.GrammarDigestSemantics,
                Path.GetExtension(projectPath).ToLowerInvariant(),
                BatchInvocationEvidence.DigestSource(projectPath),
                parserDigest(),
                .. settings.OrderBy(setting => setting.Key, StringComparer.Ordinal).Select(setting => setting.Key + "=" + setting.Value),
            ];
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The length and last write time of each input, which a change put back again still moves; null when one cannot be read.
    /// Never part of the identity, so a restored project keeps its entry.
    /// </summary>
    public static string? StampOf(string projectPath)
    {
        try
        {
            var store = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(MachineScope.FullPath(projectPath))!, "WritingSystemStore"));
            FileInfo[] systems = store.Exists ? store.GetFiles("*.ldml") : [];
            IEnumerable<FileInfo> inputs = [new(projectPath), .. systems.OrderBy(file => file.Name, StringComparer.Ordinal)];
            return string.Join('\n', inputs.Select(file => FormattableString.Invariant($"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The remembered digest, or null; never touches the file's timestamps.</summary>
    public static string? Peek(string cacheRoot, string identity)
    {
        var path = PathOf(cacheRoot, identity);
        try
        {
            if (!File.Exists(path)) return null;
            var digest = File.ReadAllText(path);
            return IsDigest(digest) ? digest : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The remembered digest, or null; reading an entry counts as using it.</summary>
    public static string? Read(string cacheRoot, string identity)
    {
        var digest = Peek(cacheRoot, identity);
        if (digest is null) return null;
        var path = PathOf(cacheRoot, identity);
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return digest;
    }

    /// <summary>Whether <paramref name="digest"/> is <c>sha256:</c> and 64 lowercase hex digits.</summary>
    public static bool IsDigest(string? digest) => digest is not null && Digest().IsMatch(digest);

    public static void Write(string cacheRoot, string identity, string digest)
    {
        var path = PathOf(cacheRoot, identity);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, digest);
            File.Move(temporary, path, true);
        }
        // An entry only saves a parser run, so a cache that cannot be written fails no query.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // Twin batches key their indexes under a subfolder; the entries are shared with the folder above it.
    private static string PathOf(string cacheRoot, string identity)
    {
        var folder = new DirectoryInfo(cacheRoot);
        var shared = folder.Name == RealizesParseIndexCache.TwinsFolder && folder.Parent is { } parent ? parent.FullName : cacheRoot;
        return Path.Combine(shared, identity + Extension);
    }

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    private static partial Regex Digest();
}
