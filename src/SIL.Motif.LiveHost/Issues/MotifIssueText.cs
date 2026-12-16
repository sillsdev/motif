using SIL.LCModel;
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
    private readonly ProjectWritingSystems _writingSystems;
    private readonly MarkdownOptions _options;

    public MotifIssueText(LcmCache cache)
    {
        _writingSystems = new ProjectWritingSystems(cache);
        _options = MotifMarkdownOptions.For(cache, cache.ProjectId.Name);
    }

    /// <summary>The paragraphs of <paramref name="markdown"/> as an StText holds them.</summary>
    /// <exception cref="MotifIssueWriteException">The Markdown has an error, such as a mark that never closes.</exception>
    public IReadOnlyList<TextParagraph> Parse(string markdown)
    {
        var read = MarkdownConverter.Parse(markdown, _options);
        var errors = read.Diagnostics.Where(item => item.Severity == MarkdownSeverity.Error).Select(item => item.Message).ToList();
        if (errors.Count != 0)
            throw new MotifIssueWriteException(RefusalCodes.IssueInvalid, "The text is not valid FieldWorks Markdown: " + string.Join("; ", errors));
        return TsStringConversion.ToTextParagraphs(read.Document, _writingSystems);
    }

    /// <summary>A paragraph holding <paramref name="text"/> exactly as typed, styled like any other, so no mark in it is read as Markdown.</summary>
    public TextParagraph Plain(string text, int ws) =>
        new(null, TsStringUtils.MakeString(text, ws), Parse("x")[0].StyleRules);

    /// <summary>The paragraph as Markdown, or as plain text with <paramref name="problem"/> set when FieldWorks Markdown cannot write it back unchanged.</summary>
    /// <param name="paragraph">The stored paragraph.</param>
    /// <param name="problem">Why the Markdown writer refused, or null.</param>
    /// <param name="write">The writer to use; the one that reads the paragraph when null.</param>
    public string ToMarkdownOrPlain(IStTxtPara paragraph, out string? problem, Func<IStTxtPara, string>? write = null)
    {
        problem = null;
        try
        {
            return (write ?? ToMarkdown)(paragraph);
        }
        catch (MarkdownWriteException failure)
        {
            problem = failure.Message;
            return paragraph.Contents?.Text ?? "";
        }
    }

    /// <summary>One stored paragraph as Markdown, with its runs, writing systems and links.</summary>
    public string ToMarkdown(IStTxtPara paragraph)
    {
        if (paragraph.Contents is null) return "";
        var model = TsStringConversion.ToParagraph(paragraph.Contents, paragraph.StyleRules, null, _writingSystems);
        return MarkdownConverter.ToMarkdown([model], _options).TrimEnd('\n');
    }
}
