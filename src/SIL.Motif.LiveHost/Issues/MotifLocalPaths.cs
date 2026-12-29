using System.Globalization;
using System.Text.RegularExpressions;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>
/// What counts as a path on someone's machine, for both finding one in a copy and cutting it to its file name.
/// </summary>
public static class MotifLocalPaths
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly string[] HomeFolders = ["home", "Users", "Documents and Settings"];

    // A folder of home folders followed at once by a name, however its separators are written.
    private static readonly Regex HomeFolder = new(
        $@"(?<![\\/])[\\/]+(?:{string.Join("|", HomeFolders)})(?=[\\/]+[^\s\\/<>""'`|?*\u201c\u201d\u2018\u2019])", Options);

    // A break written as an escape inside a JSON string.
    private const string Escape = @"(?<=\\[nrtfb])";

    // Before a drive written with forward slashes, or a slash that begins a path: no word and no other slash.
    private const string Open = @"(?<![\p{L}\p{M}\p{N}_.~\\/])";

    /// <summary>An absolute path outside the home folders.</summary>
    internal static readonly Regex OtherPath = new(
        $@"(?:(?<!\w)|{Escape})[a-z]:\\[^<>""|?*\r\n]*|(?:{Open}|{Escape}|(?<=file:/{{1,3}}))[a-z]:/[^<>""|?*\r\n]*|" +
        @"(?<![\w:\\])(?:\\\\)+[\w.$-]+\\+[^<>""|?*\r\n]*|" +
        @"(?<![\w.<])/(?:mnt|media|srv|opt|var|tmp|data|root|Volumes|private)/[^<>""\s]*", Options);

    // Where a path may begin: a file address, a drive, or a slash that no word, web address or relative path holds.
    private static readonly Regex Start = new(
        $@"(?:(?<![\p{{L}}\p{{N}}_])|{Escape})(?:file:(?=[\\/])|[a-z]:(?=\\))[\\/]+|(?:{Open}|{Escape})[a-z]:/+|" +
        $@"(?:{Open}(?<!:(?=\\?/\\?/))|{Escape}(?=/|\\\\))[\\/]+(?=[^\\/\s""'<>|])", Options);

    private static readonly Regex Separators = new(@"[\\/]+", Options);

    private static readonly Regex Extension = new(@"\.[\p{L}\p{N}]{1,8}$", Options);

    private static readonly Regex Slashes = new("/{2,}", Options);

    private static readonly Regex Drive = new("^(?:[a-z]|file):$", Options);

    // An escaped line break or tab.
    private static readonly Regex EscapedBreak = new(@"(?<!\\)\\[nrt]", RegexOptions.CultureInvariant);

    private static readonly char[] UnquotedEnds =
        [' ', '\t', '\r', '\n', '\u2028', '\u2029', '<', '>', '"', '|', '`', '\u201d', '\u00bb'];

    private static readonly char[] LineEnds = ['\r', '\n', '\u2028', '\u2029'];

    private static readonly char[] Punctuation =
        ['.', ',', ';', ':', ')', ']', '}', '!', '?', '`', '\'', '\u2019', '\u201d', '\u00bb'];

    private static readonly Lazy<Regex?> Own = new(Profile);

    /// <summary>
    /// The folder part of every local path in <paramref name="text"/> that can be cut safely: removing the ranges leaves
    /// each path's file name and every other character. A path has no range when its end cannot be told, or when what
    /// would be kept may be an account's name or a piece of prose.
    /// </summary>
    /// <param name="text">Prose, JSON or a bare path.</param>
    /// <param name="wholeValue">Whether a path at the start of the text is all of it, so that it may hold spaces.</param>
    public static IReadOnlyList<(int Start, int Length)> Folders(string text, bool wholeValue = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        var starts = Start.Matches(text);
        var ranges = new List<(int, int)>();
        var profile = Own.Value;
        var consumed = 0;
        for (var index = 0; index < starts.Count; index++)
        {
            var start = starts[index].Index;
            if (start < consumed) continue;
            var next = index + 1;
            while (next < starts.Count && starts[next].Index < start + starts[index].Length) next++;
            var limit = next < starts.Count ? starts[next].Index : text.Length;
            var whole = wholeValue && text.AsSpan(0, start).IsWhiteSpace() && text.IndexOfAny(LineEnds) < 0;
            if (End(text, start, limit, whole) is not { } end) continue;
            var path = text[start..end];
            if (!IsLocal(path, profile)) continue;
            consumed = end;
            if (FileName(path, profile) is { } name && name > 0) ranges.Add((start, name));
        }
        return ranges;
    }

    /// <summary>
    /// Whether the text holds anyone's home folder, or the last two parts of <paramref name="profile"/> after any prefix.
    /// </summary>
    public static bool IsHomePath(string text, Regex? profile)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (profile?.IsMatch(Plain(text)) == true) return true;
        var read = Uri.UnescapeDataString(text);
        return HomeFolder.Matches(read).Any(match => Counts(read, match.Index));
    }

    // A home folder counts unless the word before it is part of a web address or a relative path. That word is read
    // both as it stands and as beginning after a JSON escape, since a Windows path holds the same two characters.
    private static bool Counts(string text, int at)
    {
        for (var start = at; start > 0; start--)
        {
            var before = text[start - 1];
            if (IsBreak(before)) return IsRooted(text.AsSpan(start, at - start));
            if (start > 1 && text[start - 2] == '\\' && before is 'n' or 'r' or 't' or 'f' or 'b' &&
                IsRooted(text.AsSpan(start, at - start)))
                return true;
        }
        return IsRooted(text.AsSpan(0, at));
    }

    private static bool IsBreak(char value) => char.IsWhiteSpace(value) || "\"'`()[]{}<>=,;|".Contains(value) ||
        char.GetUnicodeCategory(value) is UnicodeCategory.InitialQuotePunctuation or
            UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation ||
        value is '\u2013' or '\u2014';

    // Nothing, a root, a drive, a file address or a label such as "path:" before a root.
    private static bool IsRooted(ReadOnlySpan<char> before)
    {
        if (before.Length == 0 || before[0] is '/' or '\\') return true;
        var last = before[^1];
        if (!char.IsLetterOrDigit(last) && last is not ('_' or '.' or '~')) return true;
        if (before.Contains("file:", StringComparison.OrdinalIgnoreCase)) return true;
        var colon = before.IndexOf(':');
        if (colon < 0 || before[..colon].IndexOfAny('/', '\\') >= 0) return false;
        var rest = before[(colon + 1)..];
        // Two separators after a scheme begin a web address.
        return colon == 1 || (rest.Length > 0 && rest[0] is '/' or '\\' && (rest.Length == 1 || rest[1] is not ('/' or '\\')));
    }

    internal static Regex? Profile()
    {
        var parts = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).TakeLast(2).ToList();
        if (parts.Count == 0) return null;
        var start = parts.Count == 1 ? "/" : @"(?<![\p{L}\p{N}])";
        return new Regex(start + string.Join("/", parts.Select(Regex.Escape)) + @"(?![\p{L}\p{N}_-])", Options);
    }

    private static string Plain(string text) => Slashes.Replace(Uri.UnescapeDataString(text).Replace('\\', '/'), "/");

    // Null when the text does not say where the path ends.
    private static int? End(string text, int start, int limit, bool whole)
    {
        var close = start > 0 ? Closing(text[start - 1]) : '\0';
        if (close != '\0')
        {
            // A quote written as \" inside a JSON string closes the same way.
            var escaped = start > 1 && text[start - 2] == '\\';
            int? closed = null;
            for (var at = start; at < text.Length && Array.IndexOf(LineEnds, text[at]) < 0; at++)
            {
                if (text[at] != close || (close is '\'' or '\u2019' && at + 1 < text.Length && char.IsLetterOrDigit(text[at + 1])))
                    continue;
                var slashes = 0;
                while (at - slashes - 1 >= start && text[at - slashes - 1] == '\\') slashes++;
                if (slashes % 2 == (escaped ? 1 : 0)) closed = escaped ? at - 1 : at;
                break;
            }
            // Quotes that hold a second path are read as unquoted, so that neither path takes the other's words.
            if (closed is null || closed <= limit) return closed is { } quoted ? BeforeEscape(text, start, quoted) : null;
        }
        if (whole && limit == text.Length) return text.TrimEnd().Length;
        var end = text.IndexOfAny(UnquotedEnds, start);
        end = Math.Min(end < 0 ? text.Length : end, limit);
        var broken = BeforeEscape(text, start, end);
        if (broken < end || end == limit) return broken;
        // A folder's name may hold spaces, so a later slash on the line may belong to this path.
        var lineEnd = text.IndexOfAny(LineEnds, end, limit - end);
        var after = text.AsSpan(end, (lineEnd < 0 ? limit : lineEnd) - end);
        return after.IndexOfAny('/', '\\') < 0 ? end : null;
    }

    // Where an escaped line break or tab ends the path before its end, in a path that doubles its backslashes or has
    // forward slashes; elsewhere the same two characters are a separator and a folder's first letter.
    private static int BeforeEscape(string text, int start, int end)
    {
        foreach (Match match in EscapedBreak.Matches(text[start..end]))
        {
            var held = text.AsSpan(start, match.Index);
            if (held.Contains('/') || held.Contains(@"\\", StringComparison.Ordinal)) return start + match.Index;
        }
        return end;
    }

    private static char Closing(char opening) => opening switch
    {
        '"' or '\'' or '`' => opening,
        '\u201c' => '\u201d',
        '\u2018' => '\u2019',
        '\u00ab' => '\u00bb',
        _ => '\0',
    };

    private static bool IsLocal(string path, Regex? profile)
    {
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return true;
        // Backslashes doubled by JSON, once or more, are read as one.
        var read = path;
        while (read.StartsWith(@"\\\\", StringComparison.Ordinal)) read = read.Replace(@"\\", @"\");
        if (IsHomePath(read, profile)) return true;
        return OtherPath.Match(read) is { Success: true, Index: 0 };
    }

    // Where the file name begins, or null when keeping it could keep the name of someone's account or cut prose.
    private static int? FileName(string path, Regex? profile)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var separators = Separators.Matches(trimmed);
        if (separators.Count == 0) return null;
        var at = separators[^1].Index + separators[^1].Length;
        var name = trimmed[at..];
        if (name is "." or ".." || name.EndsWith(':') || name.Trim(Punctuation).Length == 0) return null;
        var parts = Separators.Split(trimmed[..separators[^1].Index]);
        if (HomeFolders.Contains(parts[^1], StringComparer.OrdinalIgnoreCase) ||
            HomeFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
            return null;
        if (!Extension.IsMatch(name.TrimEnd(Punctuation)))
        {
            // A name without an extension needs two folders above it: below the home folder, where there is one.
            var home = Array.FindIndex(parts, part => HomeFolders.Contains(part, StringComparer.OrdinalIgnoreCase));
            if (parts.Skip(home + 1).Count(part => part is not ("" or "." or "..") && !Drive.IsMatch(part)) < 2)
                return null;
        }
        var own = profile?.Match(Plain(trimmed));
        return own is { Success: true } && own.Index + own.Length == Plain(trimmed).Length ? null : at;
    }
}
