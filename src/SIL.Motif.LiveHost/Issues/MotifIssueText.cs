using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.RichText;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;
using SIL.TextEditing.Project;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>
/// Reads and writes the rich text of an issue record as FieldWorks Markdown, the notation the Guide uses, so styled runs,
/// other writing systems and <c>silfw://</c> links are kept in the record's own StText paragraphs.
/// </summary>
internal sealed class MotifIssueText
{
    private readonly IWritingSystemHandles _writingSystems;
    private readonly MarkdownOptions _options;

    public MotifIssueText(LcmCache cache)
        : this(new ProjectWritingSystems(cache), MotifMarkdownOptions.For(cache, cache.ProjectId.Name))
    {
    }

    public MotifIssueText(IWritingSystemHandles writingSystems, MarkdownOptions options)
    {
        _writingSystems = writingSystems;
        _options = options;
    }

    /// <summary>The paragraphs of <paramref name="markdown"/> as an StText holds them.</summary>
    /// <exception cref="MotifIssueWriteException">The Markdown has an error, such as a mark that never closes.</exception>
    public IReadOnlyList<TextParagraph> Parse(string markdown)
    {
        // A raw angle bracket is the literal text the writer typed, by the rule every Motif text field shares.
        var read = MarkdownConverter.Parse(ProposalTextChecker.Normalize(markdown), _options);
        var errors = read.Diagnostics.Where(item => item.Severity == MarkdownSeverity.Error).Select(item => item.Message).ToList();
        if (errors.Count != 0)
            throw new MotifIssueWriteException(RefusalCodes.IssueInvalid,
                "The text is not valid FieldWorks Markdown: " + string.Join("; ", errors) + ". To write a character such as * _ [ ` or a backslash as itself, " +
                "put a backslash before it (\\* \\_ \\[ \\` \\\\); nothing was written.");
        return TsStringConversion.ToTextParagraphs(read.Document, _writingSystems);
    }

    /// <summary>
    /// <paramref name="markdown"/> as paragraphs, with <paramref name="prefix"/> in front of the first as plain text that is never read as Markdown;
    /// a blank <paramref name="markdown"/> gives the prefix alone.
    /// </summary>
    public IReadOnlyList<TextParagraph> Prefixed(string prefix, string? markdown, int ws)
    {
        var paragraphs = string.IsNullOrWhiteSpace(markdown) ? [Plain("", ws)] : Parse(markdown.Trim()).ToList();
        var builder = paragraphs[0].Contents.GetBldr();
        builder.ReplaceTsString(0, 0, TsStringUtils.MakeString(prefix, ws));
        paragraphs[0] = new TextParagraph(null, builder.GetString(), paragraphs[0].StyleRules);
        return paragraphs;
    }

    /// <summary>A paragraph holding <paramref name="text"/> exactly as typed, styled like any other, so no mark in it is read as Markdown.</summary>
    public TextParagraph Plain(string text, int ws) =>
        new(null, TsStringUtils.MakeString(text, ws), Parse("x")[0].StyleRules);

    /// <summary>The paragraph as Markdown, or as plain text with <paramref name="problem"/> set when FieldWorks Markdown cannot write it back unchanged.</summary>
    /// <param name="contents">The stored text, null when the paragraph has none.</param>
    /// <param name="styleRules">The paragraph's own style.</param>
    /// <param name="problem">Why the Markdown writer refused, or null.</param>
    /// <param name="write">The writer to use; the one that reads the paragraph when null.</param>
    public string ToMarkdownOrPlain(ITsString? contents, ITsTextProps? styleRules, out string? problem, Func<string>? write = null)
    {
        problem = null;
        try
        {
            return write is not null ? write() : contents is null ? "" : ToMarkdown(contents, styleRules);
        }
        catch (MarkdownWriteException failure)
        {
            problem = failure.Message;
            return contents?.Text ?? "";
        }
    }

    /// <summary>The contents as Markdown, or as plain text when FieldWorks Markdown cannot write them.</summary>
    public string ToMarkdownOrPlain(ITsString contents, ITsTextProps? styleRules)
    {
        try
        {
            return ToMarkdown(contents, styleRules);
        }
        catch (MarkdownWriteException)
        {
            return contents.Text ?? "";
        }
    }

    /// <summary>One stored paragraph as Markdown, with its runs, writing systems and links.</summary>
    public string ToMarkdown(IStTxtPara paragraph) => paragraph.Contents is null ? "" : ToMarkdown(paragraph.Contents, paragraph.StyleRules);

    /// <summary>A paragraph's contents as Markdown.</summary>
    public string ToMarkdown(ITsString contents, ITsTextProps? styleRules)
    {
        var model = TsStringConversion.ToParagraph(contents, styleRules, null, _writingSystems);
        return MarkdownConverter.ToMarkdown([model], _options).TrimEnd('\n');
    }
}
