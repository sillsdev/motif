using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Assess;

/// <summary>The words a list names and, for a file, where it came from and the counts it gave.</summary>
/// <param name="Words">The words in file order, as written once trimmed; duplicates are kept.</param>
/// <param name="List">The file's name, hash and counts; null when the words were typed.</param>
public sealed record WordListContents(IReadOnlyList<string> Words, SelectionWordList? List);

/// <summary>One line of an expectation list: its word, and the analysis id and reason when the line gives them.</summary>
public sealed record ExpectationLine(int Line, string Word, string? AnalysisId, string? Reason)
{
    /// <summary>The line as declared: the word, then the id and the reason when given, separated by TABs.</summary>
    public string Declaration => Reason is null
        ? AnalysisId is null ? Word : Word + "\t" + AnalysisId
        : Word + "\t" + AnalysisId + "\t" + Reason;
}

/// <summary>
/// The one reading of a word list a caller names by file path, shared by the CLI's <c>--words</c> and the
/// <c>wordsFile</c> argument of the agent tools, so both accept the same thing and refuse the same way. A line is a
/// word, or a word, a tab and a whole-number count; there is no header line.
/// </summary>
public static class WordListFile
{
    /// <summary>The maximum encoded word-file size, 8 MiB, including any initial UTF-8 signature.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    // A run of hex digits this long is a cut-off hash and no word of a reason.
    private const int MinHashRun = 16;

    /// <summary>
    /// The words to measure: the inline <paramref name="words"/>, or the words of <paramref name="wordsFile"/>
    /// (strict UTF-8, at most 8 MiB, one word per line, blank lines dropped). An empty result means no words were named.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<string>> Resolve(IReadOnlyList<string>? words, string? wordsFile)
    {
        var contents = ResolveWithCounts(words, wordsFile);
        return contents.Succeeded
            ? CommandOutcome<IReadOnlyList<string>>.Success(contents.Value!.Words)
            : CommandOutcome<IReadOnlyList<string>>.Refused(contents.Refusal!);
    }

    /// <summary>
    /// As <see cref="Resolve(IReadOnlyList{string}?, string?)"/>, but a file's words come from
    /// <paramref name="content"/> when the caller has already read it, so both see one version of the file.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<string>> Resolve(IReadOnlyList<string>? words, string? wordsFile,
        byte[]? content)
    {
        var contents = ResolveWithCounts(words, wordsFile, allowEmpty: false, content: content);
        return contents.Succeeded
            ? CommandOutcome<IReadOnlyList<string>>.Success(contents.Value!.Words)
            : CommandOutcome<IReadOnlyList<string>>.Refused(contents.Refusal!);
    }

    /// <summary>
    /// Like <see cref="Resolve(IReadOnlyList{string}?, string?)"/>, and for a file also its name, hash and the count each word was given. A count
    /// is the sum over a word's lines once the word is in NFD; a word given no count has none, which is not zero.
    /// </summary>
    public static CommandOutcome<WordListContents> ResolveWithCounts(IReadOnlyList<string>? words, string? wordsFile)
        => ResolveWithCounts(words, wordsFile, allowEmpty: false);

    /// <summary>
    /// Reads an expectation list (<c>--expect-loss</c>, <c>--expect-capped</c>, <c>--expect-gain</c>) from
    /// <paramref name="file"/>. It reads like <see cref="Resolve(IReadOnlyList{string}?, string?)"/>, except that a file with no words is the empty set,
    /// which means nothing is expected.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<string>> ResolveExpectation(string? file)
    {
        var contents = ResolveWithCounts(null, file, allowEmpty: true, isExpectation: true);
        return contents.Succeeded
            ? CommandOutcome<IReadOnlyList<string>>.Success(contents.Value!.Words)
            : CommandOutcome<IReadOnlyList<string>>.Refused(contents.Refusal!);
    }

    /// <summary>
    /// Reads an <c>--expect-loss</c> list whose lines may name the lost analysis. It accepts what
    /// <see cref="ResolveExpectation"/> accepts. Column 2 is the id on a line of three columns or more, or when it looks
    /// like an id on a line of two; a header names the columns. Text that looks like an id must be a reading identity
    /// in the id column, so that a mistyped id never declares the whole word. When <paramref name="projectPath"/> has a
    /// current published Baseline, a single-token reason that names a Baseline object id is refused too.
    /// </summary>
    public static CommandOutcome<IReadOnlyList<ExpectationLine>> ResolveLossDeclarations(
        string file, string? projectPath = null)
    {
        var read = ReadLossLines(file);
        if (!read.Succeeded) return CommandOutcome<IReadOnlyList<ExpectationLine>>.Refused(read.Refusal!);
        var lines = read.Value!;
        if (lines.FirstOrDefault(item => item.Bad is not null) is { Bad: { } bad } first)
            return CommandOutcome<IReadOnlyList<ExpectationLine>>.Refused(Refused(RefusalCodes.AssessWordsFileBadRow,
                $"Line {first.Line.Line} of the words file '{Path.GetFileName(file)}' {bad}", file).Refusal!);
        var checkedLines = projectPath is null ? lines : WithBaselineCheck(lines, projectPath);
        if (checkedLines.FirstOrDefault(item => item.Bad is not null) is { Bad: { } motifBad } badMotif)
            return CommandOutcome<IReadOnlyList<ExpectationLine>>.Refused(Refused(RefusalCodes.AssessWordsFileBadRow,
                $"Line {badMotif.Line.Line} of the words file '{Path.GetFileName(file)}' {motifBad}", file).Refusal!);
        return CommandOutcome<IReadOnlyList<ExpectationLine>>.Success(checkedLines.Select(item => item.Line).ToArray());
    }

    /// <summary>Every line of an <c>--expect-loss</c> file, each with what is wrong with its id, if anything.</summary>
    internal static CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>> ReadLossLines(string file)
    {
        var lines = new List<(ExpectationLine Line, string? Bad)>();
        var contents = ResolveWithCounts(null, file, allowEmpty: true, isExpectation: true, lines);
        return contents.Succeeded
            ? CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Success(lines)
            : CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Refused(contents.Refusal!);
    }

    /// <summary>Reads inline <c>--expect-loss</c> lines with the same rules as a file.</summary>
    internal static CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>> ReadLossLines(
        IReadOnlyList<string> rawLines, string name)
    {
        var lines = new List<(ExpectationLine Line, string? Bad)>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', rawLines)), writable: false);
        var contents = Read(stream, name, allowEmpty: true, isExpectation: true, lines);
        return contents.Succeeded
            ? CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Success(lines)
            : CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Refused(contents.Refusal!);
    }

    /// <summary>Whether a single-token reason could be a Baseline object's Motif id.</summary>
    internal static bool IsCandidateMotifId(string text) =>
        !IsNoReason(text) && !text.Any(char.IsWhiteSpace) && CanonicalId.TryParse(text, out _);

    /// <summary>Refusal text for a bare Motif id placed in the reason column.</summary>
    internal static string BadBaselineReason(string id) =>
        $"names '{id}', which is a Motif id, not a reason, and no analysis id, which is sha256: and 64 hex digits. " +
        "Copy the id from a report, or write the reason in words.";

    /// <summary>Marks any line whose single-token reason names an object in the Baseline.</summary>
    internal static IReadOnlyList<(ExpectationLine Line, string? Bad)> WithBaselineCheck(
        IReadOnlyList<(ExpectationLine Line, string? Bad)> lines, Func<Guid, bool> isBaselineObject)
    {
        if (!lines.Any(IsCandidateReason)) return lines;
        return [.. lines.Select(item =>
            IsCandidateReason(item) && isBaselineObject(CanonicalId.Parse(item.Line.Reason!).ToGuid())
                ? (item.Line, BadBaselineReason(item.Line.Reason!))
                : item)];
    }

    private static bool IsCandidateReason((ExpectationLine Line, string? Bad) item) =>
        item.Bad is null && item.Line is { AnalysisId: null, Reason: { } reason } && IsCandidateMotifId(reason);

    private static IReadOnlyList<(ExpectationLine Line, string? Bad)> WithBaselineCheck(
        IReadOnlyList<(ExpectationLine Line, string? Bad)> lines, string projectPath)
    {
        if (!lines.Any(IsCandidateReason) || !File.Exists(projectPath)) return lines;
        var found = ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Success(lines),
            (database, project) =>
            {
                var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
                if (baseline is null)
                    return CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Success(lines);
                using var scope = BaselineReadScope.Open(baseline.FwDataPath);
                var objects = scope.Cache.ServiceLocator.ObjectRepository;
                return CommandOutcome<IReadOnlyList<(ExpectationLine Line, string? Bad)>>.Success(
                    WithBaselineCheck(lines, objects.IsValidObjectId));
            });
        return found.Succeeded ? found.Value! : lines;
    }

    private static CommandOutcome<WordListContents> ResolveWithCounts(
        IReadOnlyList<string>? words, string? wordsFile, bool allowEmpty, bool isExpectation = false,
        List<(ExpectationLine Line, string? Bad)>? lines = null, byte[]? content = null)
    {
        var inline = words ?? [];
        if (string.IsNullOrWhiteSpace(wordsFile))
        {
            var inlineLines = inline.Select((word, index) => (Number: index + 1, Text: word.Trim()))
                .Where(line => HasInnerSpace(line.Text)).ToArray();
            return inlineLines.Length == 0
                ? CommandOutcome<WordListContents>.Success(new WordListContents(inline, null))
                : MultiWord(inlineLines, "The word list", "entry", "");
        }
        if (inline.Count > 0)
            return Refused(RefusalCodes.AssessWordsAmbiguous,
                "Give either words or a words file, not both.", wordsFile);
        try
        {
            using Stream stream = content is null ? File.OpenRead(wordsFile) : new MemoryStream(content, writable: false);
            return Read(stream, wordsFile, allowEmpty, isExpectation, lines);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Refused(RefusalCodes.AssessWordsFileUnreadable,
                $"The words file '{Path.GetFileName(wordsFile)}' does not exist.", wordsFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Refused(RefusalCodes.AssessWordsFileUnreadable,
                $"The words file '{Path.GetFileName(wordsFile)}' could not be read.", wordsFile, exception.Message);
        }
    }

    /// <summary>
    /// Reads at most <see cref="MaxBytes"/> plus one sentinel byte from a caller-owned stream without closing it.
    /// The bound uses bytes actually read, independent of seek support or reported file size.
    /// </summary>
    internal static CommandOutcome<WordListContents> Read(Stream stream, string wordsFile, bool allowEmpty = false, bool isExpectation = false,
        List<(ExpectationLine Line, string? Bad)>? lines = null)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (buffer.Length < MaxBytes)
        {
            var read = stream.Read(chunk, 0, Math.Min(chunk.Length, MaxBytes - (int)buffer.Length));
            if (read == 0) break;
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == MaxBytes && stream.ReadByte() != -1)
            return Refused(RefusalCodes.AssessWordsFileTooLarge,
                $"The words file '{Path.GetFileName(wordsFile)}' exceeds 8 MiB; split it into smaller word lists and repeat the call.", wordsFile);
        var bytes = buffer.GetBuffer();
        var length = (int)buffer.Length;
        if (Array.IndexOf(bytes, (byte)0, 0, length) >= 0)
            return Refused(RefusalCodes.AssessWordsFileNotText,
                $"The words file '{Path.GetFileName(wordsFile)}' contains NUL bytes; save it as UTF-8 text with one word per line.", wordsFile);
        string text;
        try
        {
            var offset = length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, offset, length - offset);
        }
        catch (DecoderFallbackException)
        {
            return Refused(RefusalCodes.AssessWordsFileNotText,
                $"The words file '{Path.GetFileName(wordsFile)}' is not valid UTF-8 text; save it as UTF-8 with one word per line.", wordsFile);
        }
        using var reader = new StringReader(text);
        var words = new List<string>();
        var multiWord = new List<(int Number, string Text)>();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var sawContentLine = false;
        var wordCol = 0;
        string[]? header = null;
        for (var number = 1; reader.ReadLine() is { } line; number++)
        {
            if (line.Trim().Length == 0) continue;
            var columns = line.Split('\t');
            if (isExpectation && !sawContentLine && TryExpectationHeader(columns, out var headerWordCol))
            {
                sawContentLine = true;
                wordCol = headerWordCol;
                header = columns.Select(column => column.Trim().ToLowerInvariant()).ToArray();
                continue;
            }
            sawContentLine = true;
            if (wordCol >= columns.Length)
                return Refused(RefusalCodes.AssessWordsFileBadRow,
                    $"Line {number} of the words file '{Path.GetFileName(wordsFile)}' is missing its word column.", wordsFile);
            var word = columns[wordCol].Trim();
            long? count = null;
            if (isExpectation)
            {
                if (word.Length == 0)
                    return Refused(RefusalCodes.AssessWordsFileBadRow,
                        $"Line {number} of the words file '{Path.GetFileName(wordsFile)}' has an empty word column.", wordsFile);
                if (columns.Length == 2 && wordCol == 0 && !TryCount(columns[1], out count)) count = null;
            }
            else if (word.Length == 0 || columns.Length > 2 || !TryCount(columns.Length == 2 ? columns[1] : null, out count))
            {
                return Refused(RefusalCodes.AssessWordsFileBadRow,
                    $"Line {number} of the words file '{Path.GetFileName(wordsFile)}' is not a word, or a word, a tab and a whole-number count; there is no header line.", wordsFile);
            }
            words.Add(word);
            lines?.Add(LossLine(number, word, wordCol, columns, header));
            if (HasInnerSpace(word)) multiWord.Add((number, word));
            if (count is null) continue;
            var key = word.Normalize(NormalizationForm.FormD);
            var sum = counts.GetValueOrDefault(key) + count.Value;
            if (sum > int.MaxValue)
                return Refused(RefusalCodes.AssessWordsFileBadRow,
                    $"The counts of '{word}' in the words file '{Path.GetFileName(wordsFile)}' add up to more than {int.MaxValue:N0}.", wordsFile);
            counts[key] = sum;
        }
        if (multiWord.Count > 0)
            return MultiWord(multiWord, $"The words file '{Path.GetFileName(wordsFile)}'", "line", wordsFile);
        if (words.Count == 0 && !allowEmpty)
            return Refused(RefusalCodes.AssessWordsFileEmpty,
                $"The words file '{Path.GetFileName(wordsFile)}' has no words; write one word per line.", wordsFile);
        var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, length))).ToLowerInvariant();
        var list = new SelectionWordList(Path.GetFileName(wordsFile), hash,
            counts.ToDictionary(entry => entry.Key, entry => (int)entry.Value, StringComparer.Ordinal));
        return CommandOutcome<WordListContents>.Success(new WordListContents(words, list));
    }

    private static (ExpectationLine Line, string? Bad) LossLine(
        int number, string word, int wordCol, string[] columns, string[]? header)
    {
        string? At(int column) =>
            column >= 0 && column < columns.Length && columns[column].Trim() is { Length: > 0 } text ? text : null;
        var idCol = header is not null ? Array.FindIndex(header, name => name is "analysisid" or "readingidentity")
            : columns.Length > 2 || At(1) is { } second && IsNoReason(second) ? 1 : -1;
        var reasonCol = header is not null ? Array.IndexOf(header, "reason")
            : columns.Length > 2 ? 2 : idCol < 0 ? 1 : -1;
        var line = new ExpectationLine(number, word, At(idCol), At(reasonCol));
        if (line.AnalysisId is { } id && !Sha256Value.IsCanonical(id))
            return (line, $"names the analysis id '{id}', which is not sha256: and 64 hex digits. " +
                "Copy the id from the report, or leave its column empty.");
        for (var column = 0; column < columns.Length; column++)
            if (column != wordCol && column != idCol && At(column) is { } stray &&
                (LooksLikeId(stray) || column == reasonCol && IsNoReason(stray)))
                return (line, $"has the analysis id '{stray}' in column {column + 1}, where no id is read. " +
                    "Put it in column 2, or under an analysisId header.");
        return (line, null);
    }

    // Lines given as a list: as in a file, a second column that is no id is a reason, which a queued Trial drops.
    internal static IReadOnlyList<string> WithoutInlineReasons(IReadOnlyList<string> lines)
    {
        var first = lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (first is null || TryExpectationHeader(first.Split('\t'), out _)) return lines;
        return [.. lines.Select(line => line.Split('\t') is [var word, var second] && !IsNoReason(second.Trim()) ? word : line)];
    }

    private static bool LooksLikeId(string text) =>
        text.StartsWith("sha256", StringComparison.OrdinalIgnoreCase) ||
        text.Length == 64 && text.All(char.IsAsciiHexDigit) || Guid.TryParse(text, out _);

    // A second column that can only be a mistyped id. As a reason it would excuse every reading the word lost.
    internal static bool IsNoReason(string text)
    {
        if (LooksLikeId(text) || text.Length >= MinHashRun && text.All(char.IsAsciiHexDigit)) return true;
        if (text.Any(char.IsWhiteSpace) || text.Split(':', 2) is not [var kind, var id]) return false;
        return kind.TrimStart('@') is "allomorph" or "msa" or "entry" or "inflection-type" or "reading" &&
            (kind[0] == '@' || CanonicalId.TryParse(id, out _));
    }

    private static bool TryExpectationHeader(string[] columns, out int wordCol)
    {
        wordCol = 0;
        if (columns.Length < 2) return false;
        var names = columns.Select(column => column.Trim().ToLowerInvariant()).ToArray();
        if (names.Any(name => name is not ("word" or "analysisid" or "readingidentity" or "reason" or "count")))
            return false;
        var foundWord = Array.IndexOf(names, "word");
        if (foundWord < 0) return false;
        wordCol = foundWord;
        return true;
    }

    // An absent or blank count is not known; anything else must be whole digits that fit a count.
    private static bool TryCount(string? text, out long? count)
    {
        count = null;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return true;
        if (trimmed.Length > 10 || !trimmed.All(char.IsAsciiDigit)) return false;
        var value = long.Parse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture);
        count = value;
        return value <= int.MaxValue;
    }

    private static bool HasInnerSpace(string word) => word.Any(char.IsWhiteSpace);

    // One word per line; a spaced line parses as no word and would block Apply with no reason.
    private static CommandOutcome<WordListContents> MultiWord(
        IReadOnlyList<(int Number, string Text)> lines, string subject, string noun, string file)
    {
        var shown = string.Join(", ", lines.Take(5).Select(line => $"{noun} {line.Number} \"{line.Text}\""));
        var more = lines.Count > 5 ? $" and {lines.Count - 5} more" : "";
        var message = $"{subject} has {lines.Count} multi-word {noun}{(lines.Count == 1 ? "" : "s")}: {shown}{more}. " +
            $"Each {noun} must be one word with no spaces; split these onto separate {noun}s, then repeat the call.";
        return Refused(RefusalCodes.AssessWordsMultiWord, message, file);
    }

    private static CommandOutcome<WordListContents> Refused(string code, string message, string file, string? exception = null)
    {
        var facts = new Dictionary<string, string> { ["wordsFile"] = file };
        if (exception is not null) facts["exceptionDetail"] = exception;
        return CommandOutcome<WordListContents>.Refused(new Refusal(code, FailureReason.InvalidArgument, message, facts));
    }
}
