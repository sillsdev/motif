using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// The project setting <c>[parser] refuse-listed-stem-guesses</c>: whether it applies to a project's parses, the parser option it
/// becomes, and the parser key it changes so that answers made with it and without it never stand for each other.
/// </summary>
public static class ListedStemGuesses
{
    /// <summary>The setting's name in <c>&lt;project&gt;.motif.toml</c>.</summary>
    public const string SettingName = "refuse-listed-stem-guesses";

    internal const string Option = "--" + SettingName;

    private static readonly AsyncLocal<(string Path, bool Refused)?> Held = new();

    /// <summary>
    /// Whether parses of the project at <paramref name="fwDataPath"/> take the option: the setting is on and the project
    /// guesses roots at all, since PanGloss has nothing to apply it to otherwise.
    /// </summary>
    public static bool RefusedFor(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
        if (Held.Value is { } held && string.Equals(held.Path, full, HostPaths.Comparison)) return held.Refused;
        return new ProjectConfigurationReader().Read(new ProjectLocator(full, "motif")).RefuseListedStemGuesses &&
            GuessesRoots(full);
    }

    /// <summary>
    /// Holds the project's answer for the calling flow until disposed, so one command or job parses every side the same way
    /// however the file is edited meanwhile.
    /// </summary>
    public static IDisposable Hold(string fwDataPath)
    {
        var previous = Held.Value;
        var full = MachineScope.FullPath(fwDataPath);
        Held.Value = (full, RefusedFor(full));
        return new Release(previous);
    }

    /// <summary>
    /// The key that names the parser in saved answers: its executable digest alone when nothing is refused, so older keys stand,
    /// and a digest of that and the setting's name when the option applies.
    /// </summary>
    public static string ParserKey(string executableDigest, bool refused) => refused
        ? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(executableDigest + "\n" + SettingName)))
        : executableDigest;

    /// <summary>The key the project's parses are saved under with the executable at <paramref name="parserPath"/>.</summary>
    public static string ParserKeyFor(string fwDataPath, string parserPath) =>
        ParserKeyOfFile(parserPath, RefusedFor(fwDataPath));

    /// <summary>Whether <paramref name="key"/> names the executable at <paramref name="parserPath"/>, under either setting.</summary>
    public static bool NamesFile(string key, string parserPath)
    {
        var digest = BatchInvocationEvidence.DigestFile(parserPath);
        return key == digest || key == ParserKey(digest, true);
    }

    /// <summary>Whether two parser keys name one executable and differ only in this setting.</summary>
    public static bool OnlySettingDiffers(string? first, string? second) =>
        first is not null && second is not null &&
        (first == ParserKey(second, true) || second == ParserKey(first, true));

    /// <summary>Whether a completed Trial's result JSON recorded that its candidate grammar turned <c>GuessRoots</c> off.</summary>
    public static bool CandidateTurnedGuessRootsOff(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(resultJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("candidateGuessRootsOff", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>The freshness reason of a Trial made with the other value of the setting.</summary>
    public const string ChangedCode = "listed-stem-setting-changed";

    /// <summary>What a person reads when saved answers were made with the other value of the setting.</summary>
    public const string ChangedReason =
        "the project's [parser] refuse-listed-stem-guesses setting changed, so the words must be parsed again";

    /// <summary>The parser key of the executable at <paramref name="parserPath"/>.</summary>
    public static string ParserKeyOfFile(string parserPath, bool refused) =>
        ParserKey(BatchInvocationEvidence.DigestFile(parserPath), refused);

    /// <summary>
    /// Whether the project's own <c>HC/GuessRoots</c> setting guesses, which it does unless it says otherwise. An unreadable
    /// file reads as guessing, so the parser answers for it.
    /// </summary>
    public static bool GuessesRoots(string fwDataPath)
    {
        if (!string.Equals(Path.GetExtension(fwDataPath), ".fwdata", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fwDataPath)) return true;
        try
        {
            // A project file is large and asked about once a parse, so its answer is kept until it changes.
            var file = new FileInfo(fwDataPath);
            var at = (file.FullName, file.LastWriteTimeUtc.Ticks, file.Length);
            if (Guessing.TryGetValue(at, out var known)) return known;
            var guesses = Read(fwDataPath);
            Guessing[at] = guesses;
            return guesses;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return true;
        }
    }

    private static readonly ConcurrentDictionary<(string, long, long), bool> Guessing = new();

    private static bool Read(string fwDataPath)
    {
        using var stream = File.Open(fwDataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { IgnoreWhitespace = true });
        while (reader.ReadToFollowing("ParserParameters"))
        {
            using var element = reader.ReadSubtree();
            var stored = XElement.Load(element).Value;
            if (string.IsNullOrWhiteSpace(stored)) continue;
            var value = XElement.Parse(stored).Element("HC")?.Element("GuessRoots")?.Value.Trim();
            return value is null || !(value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0");
        }
        return true;
    }

    private sealed class Release((string, bool)? previous) : IDisposable
    {
        public void Dispose() => Held.Value = previous;
    }
}
