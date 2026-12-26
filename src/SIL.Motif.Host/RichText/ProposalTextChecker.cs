using System.Text;
using System.Text.RegularExpressions;
using Block = Markdig.Syntax.Block;
using CodeInline = Markdig.Syntax.Inlines.CodeInline;
using ListBlock = Markdig.Syntax.ListBlock;
using ParagraphBlock = Markdig.Syntax.ParagraphBlock;
using SIL.LCModel;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Responses;
using SIL.TextEditing;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Host.RichText;

/// <summary>A Rationale or Comment as it is to be stored, and what a reader would see as wrong in it.</summary>
/// <param name="Text">The text as written, with only the tidy-ups that keep its meaning when it is clean.</param>
/// <param name="Findings">Only what a reader would see as wrong (ADR 0006 decision 6); empty when the text is clean.</param>
public sealed record CheckedProposalText(string Text, IReadOnlyList<TextFinding> Findings)
{
    /// <summary>Whether the text has no findings.</summary>
    public bool IsClean => Findings.Count == 0;

    /// <summary>
    /// Whether the text needed the project and its Baseline could not be read, so only the markup was checked.
    /// </summary>
    public bool ProjectUnavailable { get; init; }

    /// <summary>What is not wrong enough to refuse the text: a motif-query or motif-show block the block parser found a problem in. The block is stored as written.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Checks a Proposal's Rationale or Comment as FieldWorks Markdown (ADR 0006). Unmarked text is the project's default
/// analysis writing system. Every error the parser reports is a finding unless it is only a spelling note or a code
/// span, which is plain analysis text (ADR 0006 rule 8), and so are a link to a deleted object and what a CommonMark reader would show differently from FieldWorks: a numbered list FieldWorks would renumber.
/// A raw <c>&lt;</c> is escaped first (<see cref="Normalize"/>). The text is stored as written; when it is clean, a list that starts on the line after a paragraph line gets the
/// blank line before it that FieldWorks needs to read it as a list (the author's intent is plain), line endings become LF, trailing whitespace at its end goes and a path link gains its <c>guid=</c>, and only if
/// reading the tidied text gives the same paragraphs.
/// </summary>
public static class ProposalTextChecker
{
    /// <summary>A <c>motif-query</c> or <c>motif-show</c> fence with no closing fence, which would hide all text after it.</summary>
    public const string BlockUnclosed = "motif.block.unclosed";

    /// <summary>A numbered list that starts at a number other than 1, which FieldWorks numbers from 1.</summary>
    public const string ListRenumbered = "motif.list.renumbered";

    // Spelling notes the stored text keeps or the next export rewrites; every other error is a finding.
    private static readonly HashSet<string> TidyUps = new(StringComparer.Ordinal)
    {
        MarkdownDiagnosticIds.LinkStalePath,
        MarkdownDiagnosticIds.LinkRebound,
        MarkdownDiagnosticIds.LinkUrlRebuilt,
        MarkdownDiagnosticIds.Unnormalizable,
        MarkdownDiagnosticIds.PropUnknownNumber,
    };

    // Not errors to the parser, but a reader sees them.
    private static readonly HashSet<string> AlsoVisible = new(StringComparer.Ordinal) { MarkdownDiagnosticIds.LinkBroken };

    private static readonly Markdig.MarkdownPipeline Located = Markdig.MarkdownExtensions.UsePreciseSourceLocation(new Markdig.MarkdownPipelineBuilder()).Build();

    private static readonly Regex ProjectAttribute = new(@"\{[^}]*(?<![\w-])(?:ws|custom-style|style)=", RegexOptions.CultureInvariant);

    /// <summary>
    /// The one place a raw <c>&lt;</c> in authored text is fixed, for a Rationale, a Comment, a Guide decision, a Guide
    /// edit and a record field value alike: FieldWorks reads a bare tag, autolink or HTML block as unsupported markup, so
    /// each is escaped as the reader's own fix says, a backslash before the bracket, and then reads as the literal text the
    /// author typed. Only a finding whose fix escapes angle brackets and nothing else is applied (a code span's backticks
    /// are never touched), so the meaning cannot change. Query and show fences are left as written.
    /// </summary>
    /// <param name="text">The authored text.</param>
    /// <param name="inline">Whether the text is one inline run of Markdown (a Guide decision part) and not blocks.</param>
    public static string Normalize(string text, bool inline = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.IndexOf('<', StringComparison.Ordinal) < 0) return text;
        var options = Options(null, null);
        var readable = MaskQueryBlocks(text);
        for (var pass = 0; ; pass++)
        {
            IReadOnlyList<MarkdownDiagnostic> diagnostics;
            string source;
            if (inline)
            {
                var read = MarkdownConverter.ParseInline(readable, options);
                (diagnostics, source) = (read.Diagnostics, read.Source);
            }
            else
            {
                var read = MarkdownConverter.Parse(readable, options);
                (diagnostics, source) = (read.Diagnostics, read.Source);
            }
            if (source.Length != readable.Length) break;
            var edits = new List<(int Start, int End, string Replacement)>();
            foreach (var diagnostic in diagnostics.OrderBy(item => item.Start))
            {
                if (diagnostic.Id != MarkdownDiagnosticIds.UnsupportedMarkup || diagnostic.Severity != MarkdownSeverity.Error ||
                    diagnostic.Observed is not { } observed || diagnostic.Replacement is not { } replacement ||
                    observed.IndexOf('<', StringComparison.Ordinal) < 0 || observed.Contains('`') ||
                    replacement != observed.Replace("<", "\\<", StringComparison.Ordinal) ||
                    diagnostic.Start < 0 || diagnostic.End > readable.Length || diagnostic.End - diagnostic.Start != observed.Length ||
                    string.CompareOrdinal(readable, diagnostic.Start, observed, 0, observed.Length) != 0) continue;
                if (edits.Count > 0 && diagnostic.Start < edits[^1].End) continue;
                edits.Add((diagnostic.Start, diagnostic.End, replacement));
            }
            if (edits.Count == 0) break;
            // Each pass adds a backslash, so a fixed point comes in far fewer passes than the text is long.
            if (pass > text.Length)
                throw new InvalidOperationException("The text's raw < could not be escaped to a fixed point.");
            var written = new StringBuilder(text);
            var masked = new StringBuilder(readable);
            foreach (var (start, end, replacement) in Enumerable.Reverse(edits))
            {
                written.Remove(start, end - start).Insert(start, replacement);
                masked.Remove(start, end - start).Insert(start, replacement);
            }
            (text, readable) = (written.ToString(), masked.ToString());
        }
        return text;
    }

    /// <summary>
    /// Whether checking <paramref name="text"/> needs the project: it links to an object of the project or names a
    /// writing system or style, and its markup reads without an error. Other text checks the same without one.
    /// </summary>
    public static bool NeedsProject(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Normalize(text);
        var parsed = MarkdownConverter.Parse(MaskQueryBlocks(text), Options(null, null));
        var codeSpans = CodeSpans(parsed);
        var errors = parsed.Diagnostics
            .Where(diagnostic => diagnostic.Severity == MarkdownSeverity.Error && !InCodeSpan(diagnostic, codeSpans)).ToArray();
        if (errors.Any(diagnostic => !diagnostic.Id.StartsWith("fwmd.link.", StringComparison.Ordinal))) return false;
        return errors.Any(diagnostic => diagnostic.Id == MarkdownDiagnosticIds.LinkNotFound) ||
            parsed.Objects.Any(item => item.Kind != MarkdownObjectKind.ExternalLink) ||
            ProjectAttribute.IsMatch(text);
    }

    /// <summary>
    /// Checks <paramref name="text"/> against the project open in <paramref name="cache"/>, whose name is
    /// <paramref name="projectName"/>; with no cache only the markup is checked and a link must carry its GUID.
    /// </summary>
    public static CheckedProposalText Check(string text, LcmCache? cache, string? projectName)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Normalize(text);
        var options = Options(cache, projectName);
        var parsed = MarkdownConverter.Parse(MaskQueryBlocks(text), options);
        var codeSpans = CodeSpans(parsed);
        var findings = parsed.Diagnostics
            .Where(diagnostic => IsFinding(diagnostic) && !InCodeSpan(diagnostic, codeSpans))
            .Concat(Structure(parsed))
            .OrderBy(diagnostic => diagnostic.Start)
            .Select(diagnostic => new TextFinding(diagnostic.Id, diagnostic.Line, diagnostic.Column, diagnostic.Message)
            {
                Observed = diagnostic.Observed,
                Replacement = diagnostic.Replacement,
            }).ToList();
        var blocks = GuideQueryBlocks.Parse(text).Diagnostics;
        findings.AddRange(blocks.Where(d => d.Kind == GuideBlockDiagnosticKind.UnclosedBlock).Select(d => new TextFinding(
            BlockUnclosed, d.Line, 1, $"This block has no closing fence, so it would hide the rest of the text. Close it with ```.")));
        findings.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Column.CompareTo(b.Column));
        var warnings = blocks.Where(d => d.Kind != GuideBlockDiagnosticKind.UnclosedBlock)
            .Select(d => $"line {d.Line}: {d.Message} The block is kept as written.").ToArray();
        if (findings.Count > 0) return new CheckedProposalText(text, findings) { Warnings = warnings };
        var (spaced, insertedLines) = WithBlankLinesBeforeLists(text, parsed);
        if (spaced != text)
        {
            // The blank line is what FieldWorks needs; the new text must read clean, or it is kept as written.
            var rechecked = Check(spaced, cache, projectName);
            var remappedFindings = rechecked.IsClean ? rechecked.Findings : RemapLines(rechecked.Findings, insertedLines);
            return new CheckedProposalText(rechecked.IsClean ? rechecked.Text : text, remappedFindings)
            {
                Warnings = warnings,
                ProjectUnavailable = rechecked.ProjectUnavailable,
            };
        }
        return new CheckedProposalText(Tidied(text, parsed, options), []) { Warnings = warnings };
    }

    /// <summary>
    /// Whether a reader would see what the parser reported as wrong: any error but a spelling note, so an id this
    /// checker does not know blocks, and a link to a deleted object.
    /// </summary>
    public static bool IsFinding(MarkdownDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return diagnostic.Severity == MarkdownSeverity.Error ? !TidyUps.Contains(diagnostic.Id) : AlsoVisible.Contains(diagnostic.Id);
    }

    // Query and show fences are kept as written; the reader sees same-length filler, so offsets hold.
    private static string MaskQueryBlocks(string text)
    {
        var spans = GuideQueryBlocks.Spans(text);
        if (spans.Count == 0) return text;
        var masked = text.ToCharArray();
        foreach (var span in spans)
            for (var i = span.Start; i < span.End; i++)
                if (masked[i] is not ('\n' or '\r')) masked[i] = 'x';
        return new string(masked);
    }

    // Where CommonMark reads a code span: its backticks are plain text (ADR 0006 rule 8), never a finding.
    private static (int Start, int End)[] CodeSpans(MarkdownParseResult parsed) =>
        Markdig.Syntax.MarkdownObjectExtensions.Descendants<CodeInline>(Markdig.Markdown.Parse(parsed.Source, Located))
            .Select(code => (code.Span.Start, code.Span.End + 1)).ToArray();

    private static bool InCodeSpan(MarkdownDiagnostic diagnostic, (int Start, int End)[] codeSpans) =>
        diagnostic.Id == MarkdownDiagnosticIds.UnsupportedMarkup &&
        codeSpans.Any(span => span.Start <= diagnostic.Start && diagnostic.End <= span.End);

    // CommonMark starts a list right after a paragraph line; FieldWorks needs a blank line there.
    private static (string Text, IReadOnlyList<int> InsertedLines) WithBlankLinesBeforeLists(string text, MarkdownParseResult parsed)
    {
        var inserts = new List<(int At, int ZeroBasedLine, string Eol)>();
        Block? previous = null;
        foreach (var block in Markdig.Markdown.Parse(parsed.Source))
        {
            if (block is ListBlock list && previous is ParagraphBlock paragraph && LastLine(parsed.Source, paragraph) + 1 == list.Line)
            {
                var lineStart = parsed.Source.LastIndexOf('\n', Math.Max(list.Span.Start - 1, 0)) + 1;
                inserts.Add((lineStart, list.Line, lineStart >= 2 && parsed.Source[lineStart - 2] == '\r' ? "\r\n" : "\n"));
            }
            previous = block;
        }
        if (inserts.Count == 0 || parsed.Source.Length != text.Length) return (text, []);
        var ordered = inserts.OrderBy(item => item.ZeroBasedLine).ToArray();
        var insertedLines = new int[ordered.Length];
        for (var i = 0; i < ordered.Length; i++) insertedLines[i] = ordered[i].ZeroBasedLine + 1 + i;
        var spaced = new StringBuilder(text);
        foreach (var (at, _, eol) in ordered.OrderByDescending(item => item.At)) spaced.Insert(at, eol);
        return (spaced.ToString(), insertedLines);
    }

    internal static IReadOnlyList<TextFinding> RemapLines(IReadOnlyList<TextFinding> findings, IReadOnlyList<int> insertedLines)
    {
        if (findings.Count == 0 || insertedLines.Count == 0) return findings;
        return findings.Select(finding =>
        {
            var shift = insertedLines.Count(line => line < finding.Line);
            return shift == 0 ? finding : finding with { Line = finding.Line - shift };
        }).ToArray();
    }

    // CommonMark keeps a list's first number; FieldWorks numbers every list from 1.
    private static IEnumerable<MarkdownDiagnostic> Structure(MarkdownParseResult parsed)
    {
        foreach (var block in Markdig.Markdown.Parse(parsed.Source))
        {
            if (block is ListBlock list)
            {
                if (list.IsOrdered && list.OrderedStart is { } start && start.TrimStart('0') != "1")
                    yield return parsed.CreateDiagnostic(ListRenumbered, MarkdownSeverity.Error,
                        $"This numbered list starts at {start}, and FieldWorks numbers every list from 1. Start it at 1, " +
                        "or write the numbers as text.", list.Span.Start, list.Span.Start + start.Length);
            }
        }
    }

    private static int LastLine(string source, ParagraphBlock paragraph) =>
        paragraph.Line + source.AsSpan(paragraph.Span.Start, paragraph.Span.Length).Count('\n');

    // A tidy-up that reads back as other paragraphs would change the meaning, so the text is then kept as written.
    private static string Tidied(string text, MarkdownParseResult parsed, MarkdownOptions options)
    {
        var tidied = new StringBuilder(text);
        foreach (var link in parsed.Objects.Where(NeedsGuid).OrderByDescending(item => item.Source!.Start))
        {
            var end = link.Source!.End;
            if (text[end - 1] == '}') tidied.Insert(end - 1, " guid=" + link.Guid!.Value.ToString("D"));
            else tidied.Insert(end, "{guid=" + link.Guid!.Value.ToString("D") + "}");
        }
        var result = tidied.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd();
        if (result.Length == 0 || result == text) return text;
        var reread = MarkdownConverter.Parse(MaskQueryBlocks(result), options);
        return reread.Diagnostics.Count == parsed.Diagnostics.Count && Same(parsed.Document, reread.Document) ? result : text;

        bool NeedsGuid(MarkdownObject link)
        {
            if (link.Kind != MarkdownObjectKind.InternalLink || link.Guid is null || link.Source is null) return false;
            var spelled = text[link.Source.Start..link.Source.End];
            var opens = spelled.IndexOf("](", StringComparison.Ordinal);
            if (opens < 0 || spelled.Contains("guid=", StringComparison.Ordinal)) return false;
            var destination = spelled[(opens + 2)..];
            return !destination.StartsWith("silfw:", StringComparison.OrdinalIgnoreCase) &&
                !destination.StartsWith("motif:", StringComparison.OrdinalIgnoreCase) &&
                !destination.StartsWith("/objects/", StringComparison.Ordinal);
        }
    }

    private static bool Same(Document before, Document after) =>
        before.Paragraphs.Count == after.Paragraphs.Count &&
        before.Paragraphs.Zip(after.Paragraphs).All(pair => pair.First.Style == pair.Second.Style &&
            pair.First.Runs.Count == pair.Second.Runs.Count &&
            pair.First.Runs.Zip(pair.Second.Runs).All(runs => runs.First.Text == runs.Second.Text &&
                runs.First.Ws == runs.Second.Ws && runs.First.ObjData == runs.Second.ObjData));

    private static MarkdownOptions Options(LcmCache? cache, string? projectName) => cache is null
        ? MotifMarkdownOptions.Create(new FixedWritingSystems("en", "en"))
        : MotifMarkdownOptions.For(cache, projectName);
}
