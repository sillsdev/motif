using System.Text.RegularExpressions;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>
/// What counts as a path on someone's machine, for both finding one in a copy and cutting it to its file name.
/// </summary>
public static class MotifLocalPaths
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly string[] HomeFolders = ["home", "Users", "Documents and Settings"];

    // A folder of home folders followed at once by a name, after slashes are made one kind.
    private static readonly Regex HomeFolder = new(
        $@"/(?:{string.Join("|", HomeFolders)})/(?=[^\s/<>""'|?*])", Options);

    private static readonly char[] PathStarts = [' ', '\t', '\r', '\n', '"', '\'', '<', '>', '|', '(', '[', '=', ',', ';'];

    /// <summary>An absolute path outside the home folders.</summary>
    internal static readonly Regex OtherPath = new(
        @"(?<!\w)[a-z]:[\\/][^<>""|?*\r\n]*|(?<![\w:\\])\\\\[\w.$-]+\\[^<>""|?*\r\n]*|" +
        @"(?<![\w.<])/(?:mnt|media|srv|opt|var|tmp|data|root|Volumes|private)/[^<>""\s]*", Options);

    // Where a path may begin: a file address, a drive, or a slash after a space, a quote or other punctuation.
    private static readonly Regex Start = new(
        @"(?<![\p{L}\p{N}_])(?:file:|[a-z]:)(?=[\\/])[\\/]+|(?<=^|[\s""'(\[{=,;|>])[\\/]+(?=[^\\/\s""'<>|])", Options);

    private static readonly Regex Separators = new(@"[\\/]+", Options);

    private static readonly Regex Extension = new(@"\.[\p{L}\p{N}]{1,8}$", Options);

    private static readonly Regex Slashes = new("/{2,}", Options);

    private static readonly char[] UnquotedEnds = [' ', '\t', '\r', '\n', '\u2028', '\u2029', '<', '>', '"', '|'];

    private static readonly char[] LineEnds = ['\r', '\n', '\u2028', '\u2029'];

    private static readonly Lazy<Regex?> Own = new(Profile);

    /// <summary>
    /// The folder part of every local path in <paramref name="text"/> that can be cut safely: removing the ranges leaves
    /// each path's file name and every other character. A path whose end cannot be told, or whose last part is a home
    /// folder's own name, has no range.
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
        var plain = Plain(text);
        if (profile?.IsMatch(plain) == true) return true;
        foreach (Match match in HomeFolder.Matches(plain))
        {
            var start = match.Index == 0 ? 0 : plain.LastIndexOfAny(PathStarts, match.Index - 1) + 1;
            var before = plain[start..match.Index];
            // Nothing, a root, a drive or a file address; a web address or a relative path is no home folder.
            if (before.Length == 0 || before[0] == '/' || (before.Length > 1 && before[1] == ':') ||
                before.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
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
        var quote = start > 0 && text[start - 1] is '"' or '\'' ? text[start - 1] : '\0';
        if (quote != '\0')
        {
            // A quote written as \" inside a JSON string closes the same way.
            var escaped = start > 1 && text[start - 2] == '\\';
            int? close = null;
            for (var at = start; at < text.Length && Array.IndexOf(LineEnds, text[at]) < 0; at++)
            {
                if (text[at] != quote || (quote == '\'' && at + 1 < text.Length && char.IsLetterOrDigit(text[at + 1]))) continue;
                var slashes = 0;
                while (at - slashes - 1 >= start && text[at - slashes - 1] == '\\') slashes++;
                if (slashes % 2 == (escaped ? 1 : 0)) close = escaped ? at - 1 : at;
                break;
            }
            // Quotes that hold a second path are read as unquoted, so that neither path takes the other's words.
            if (close is null || close <= limit) return close;
        }
        if (whole && limit == text.Length) return text.TrimEnd().Length;
        var end = text.IndexOfAny(UnquotedEnds, start);
        end = Math.Min(end < 0 ? text.Length : end, limit);
        // A folder's name may hold spaces: with no file extension here, a later slash may belong to this path.
        var last = Separators.Split(text[start..end])[^1].TrimEnd('.', ',', ';', ':', ')', ']', '}', '!', '?');
        if (Extension.IsMatch(last) || limit == end) return end;
        var lineEnd = text.IndexOfAny(LineEnds, end, limit - end);
        return text.AsSpan(end, (lineEnd < 0 ? limit : lineEnd) - end).IndexOfAny('/', '\\') < 0 ? end : null;
    }

    private static bool IsLocal(string path, Regex? profile)
    {
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return true;
        // Backslashes doubled by JSON are read as one.
        var read = path.StartsWith(@"\\\\", StringComparison.Ordinal) ? path.Replace(@"\\", @"\") : path;
        if (IsHomePath(read, profile)) return true;
        return OtherPath.Match(read) is { Success: true, Index: 0 };
    }

    // Where the file name begins, or null when keeping it would keep the name of someone's home folder.
    private static int? FileName(string path, Regex? profile)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var separators = Separators.Matches(trimmed);
        if (separators.Count == 0) return null;
        var at = separators[^1].Index + separators[^1].Length;
        var name = trimmed[at..];
        if (name is "." or ".." || name.EndsWith(':')) return null;
        var parts = Separators.Split(trimmed[..separators[^1].Index]);
        if (HomeFolders.Contains(parts[^1], StringComparer.OrdinalIgnoreCase) ||
            HomeFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
            return null;
        var own = profile?.Match(Plain(trimmed));
        return own is { Success: true } && own.Index + own.Length == Plain(trimmed).Length ? null : at;
    }
}
