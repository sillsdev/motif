using SIL.Motif.Host.RichText;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>When a Rationale or Comment check needs the project, and which reports are findings (ADR 0006).</summary>
public sealed class ProposalTextCheckerTests
{
    private const string Guid = "11111111-2222-4333-8444-555555555555";

    [Theory]
    [InlineData("Why it is right.")]
    [InlineData("Some **bold** and *italic* prose\nover two lines.")]
    [InlineData("See [the guide](https://example.org/guide) for more.")]
    [InlineData("| Form | Gloss |\n| --- | --- |\n| form-1 | gloss-1 |")]
    public void TextWithNoObjectLinkOrProjectAttributeOrWithAMarkupErrorOpensNoBaseline(string text) =>
        Assert.False(ProposalTextChecker.NeedsProject(text));

    [Theory]
    [InlineData("Glosses [entry-1](/lexicon/entry-1) as the corpus does.")]
    [InlineData("Glosses [entry-1](/lexicon/entry-1){guid=" + Guid + "} as the corpus does.")]
    [InlineData("The form [text-1]{ws=qaa-x-one} is new.")]
    [InlineData("A [styled]{custom-style=Emphasis} word.")]
    [InlineData("Some <b>raw</b> HTML beside [entry-1](/lexicon/entry-1).")]
    public void ALinkToAnObjectOrAWritingSystemOrStyleAttributeNeedsTheProject(string text) =>
        Assert.True(ProposalTextChecker.NeedsProject(text));

    [Fact]
    public void ACodeSpanBesideAnObjectLinkStillNeedsTheProject() =>
        Assert.True(ProposalTextChecker.NeedsProject("Run `motif show` on [entry-1](/lexicon/entry-1)."));

    [Theory]
    [InlineData("Run `motif proposals` to see it.")]
    [InlineData("The ``double `tick` span`` and `<b>` are text.")]
    [InlineData("A span that wraps `over\ntwo lines` here.")]
    [InlineData("- item `one`\n- item two")]
    public void ACodeSpanIsPlainTextAndNoFindingAndIsKeptAsWritten(string text)
    {
        var checkedText = ProposalTextChecker.Check(text, null, null);

        Assert.Empty(checkedText.Findings);
        Assert.Equal(text, checkedText.Text);
    }

    [Theory]
    [InlineData("```motif-query\nid: forms\ntitle: Forms\nrun: motif query corpus forms\n```")]
    [InlineData("Intro.\n```motif-show\nquery: forms\n```\nOutro.")]
    [InlineData("- item\n\n~~~motif-query\nid: a\n~~~\n\n- item")]
    [InlineData("```motif-query\nnot a key value line\n```")]
    public void AMotifQueryOrShowFenceIsKeptAsWrittenAndNoFinding(string text)
    {
        var checkedText = ProposalTextChecker.Check(text, null, null);

        Assert.Empty(checkedText.Findings);
        Assert.Equal(text, checkedText.Text);
        Assert.False(ProposalTextChecker.NeedsProject(text));
    }

    [Fact]
    public void AnotherFenceIsStillAFindingAndBesideAQueryBlockKeepsItsLine()
    {
        var checkedText = ProposalTextChecker.Check("```motif-query\nid: a\n```\n\n```python\nx\n```", null, null);

        var finding = Assert.Single(checkedText.Findings, f => f.Id == "fwmd.syntax.unsupported-markup");
        Assert.Equal(5, finding.Line);
    }

    [Fact]
    public void AnUnclosedQueryBlockIsAFindingNamingItsLineEvenBeforeAnotherFence()
    {
        var checkedText = ProposalTextChecker.Check("Intro.\n\n```motif-query\nid: a\n\n```python\nx", null, null);

        var finding = Assert.Single(checkedText.Findings, f => f.Id == ProposalTextChecker.BlockUnclosed);
        Assert.Equal(3, finding.Line);
    }

    [Fact]
    public void AMalformedButClosedBlockIsAWarningAndKeptAsWritten()
    {
        const string Text = "```motif-query\nnot a key value line\n```";
        var checkedText = ProposalTextChecker.Check(Text, null, null);

        Assert.Empty(checkedText.Findings);
        Assert.Equal(Text, checkedText.Text);
        Assert.Contains("line 2", Assert.Single(checkedText.Warnings, w => w.Contains("key: value", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Some <b>raw</b> HTML.", "Some \\<b>raw\\</b> HTML.")]
    [InlineData("Raw <i>HTML</i> beside a `code span`.", "Raw \\<i>HTML\\</i> beside a `code span`.")]
    [InlineData("The <NP> node and <http://x.example>.", "The \\<NP> node and \\<http://x.example>.")]
    [InlineData("A < b and a<b and <.", "A < b and a<b and <.")]
    [InlineData("Already \\<NP> and `<b>` kept.", "Already \\<NP> and `<b>` kept.")]
    public void ARawAngleBracketIsEscapedAndTheTextIsClean(string text, string stored)
    {
        var checkedText = ProposalTextChecker.Check(text, null, null);

        Assert.Empty(checkedText.Findings);
        Assert.Equal(stored, checkedText.Text);
        Assert.Equal(stored, ProposalTextChecker.Normalize(text));
    }

    [Theory]
    [InlineData("<a><b><c><d><e><f> end")]
    [InlineData("The <NP> node and <b>bold</b> text.")]
    [InlineData("<div>\nBlock <b>x</b>\n</div>")]
    [InlineData("<div>\nBlock \\<b>x\n</div>")]
    [InlineData("Link <https://example.org> and <a@b.c>.")]
    [InlineData("Plain a < b and `<c>` and \\<d>.")]
    public void NormalizingAndCheckingTwiceChangeNothingTheSecondTime(string text)
    {
        var once = ProposalTextChecker.Normalize(text);
        Assert.Equal(once, ProposalTextChecker.Normalize(once));
        var checkedOnce = ProposalTextChecker.Check(text, null, null);
        Assert.Equal(checkedOnce.Text, ProposalTextChecker.Check(checkedOnce.Text, null, null).Text);
    }

    [Fact]
    public void AngleBracketsInAFencedCodeBlockAreLeftAsWritten()
    {
        const string Text = "Before.\n\n```\n<NP> and <b>x</b>\n```\n";

        Assert.Equal(Text, ProposalTextChecker.Normalize(Text));
    }

    [Fact]
    public void AnHtmlBlockEscapesEveryAngleBracketIncludingOneAlreadyEscaped() =>
        Assert.Equal("\\<div>\nBlock \\\\\\<b>x\n\\</div>", ProposalTextChecker.Normalize("<div>\nBlock \\<b>x\n</div>"));

    [Fact]
    public void AQueryFenceIsKeptAsWrittenWhileTheProseAroundItIsEscaped()
    {
        const string Text = "A <NP> node.\n\n```motif-query\nid: x\nrun: motif query forms --where a<b\n```\n";

        Assert.Equal(Text.Replace("A <NP>", "A \\<NP>", StringComparison.Ordinal), ProposalTextChecker.Normalize(Text));
    }

    [Fact]
    public void AThematicBreakIsStillAFindingAndNormalisingLeavesItAlone()
    {
        const string Text = "Above.\n\n---\n\nBelow.";
        var findings = ProposalTextChecker.Check(Text, null, null).Findings;

        Assert.NotEmpty(findings);
        Assert.All(findings, finding => Assert.Equal(MarkdownDiagnosticIds.UnsupportedMarkup, finding.Id));
        Assert.Equal(Text, ProposalTextChecker.Normalize(Text));
    }

    [Fact]
    public void AnErrorWhoseIdTheCheckerDoesNotKnowIsAFinding() =>
        Assert.True(ProposalTextChecker.IsFinding(new MarkdownDiagnostic("fwmd.future.unknown", MarkdownSeverity.Error, "x", 0, 1)));

    [Fact]
    public void ASpellingNoteIsNotAFindingEvenAsAnError() =>
        Assert.False(ProposalTextChecker.IsFinding(new MarkdownDiagnostic(MarkdownDiagnosticIds.LinkStalePath, MarkdownSeverity.Error, "x", 0, 1)));

    [Fact]
    public void AWarningIsAFindingOnlyForALinkToADeletedObject()
    {
        Assert.False(ProposalTextChecker.IsFinding(new MarkdownDiagnostic("fwmd.future.unknown", MarkdownSeverity.Warning, "x", 0, 1)));
        Assert.True(ProposalTextChecker.IsFinding(new MarkdownDiagnostic(MarkdownDiagnosticIds.LinkBroken, MarkdownSeverity.Warning, "x", 0, 1)));
    }

    [Fact]
    public void ANumberedListNotStartingAtOneReportsItsOneBasedLineColumnAndFixHint()
    {
        var checkedText = ProposalTextChecker.Check("Intro.\n\n3. first\n4. second", null, null);

        var finding = Assert.Single(checkedText.Findings);
        Assert.Equal(ProposalTextChecker.ListRenumbered, finding.Id);
        Assert.Equal(3, finding.Line);
        Assert.Equal(1, finding.Column);
        Assert.Contains("Start it at 1", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AListRightAfterAParagraphGetsABlankLineAndRemainsClean()
    {
        var checkedText = ProposalTextChecker.Check("Summary:\n- first\n- second", null, null);

        Assert.True(checkedText.IsClean);
        Assert.Equal("Summary:\n\n- first\n- second", checkedText.Text);
    }

    [Fact]
    public void RecheckedFindingLinesAfterInsertedBlankLinesMapBackToOriginalInput()
    {
        // End-to-end: pass 1 reads "- ```python" inside the paragraph; pass 2 reads it as a list item with a fence.
        const string input = "Intro.\n- ```python\n  x";
        var spaced = ProposalTextChecker.Check("Intro.\n\n- ```python\n  x", null, null);
        Assert.Equal(3, Assert.Single(spaced.Findings).Line);

        var checkedText = ProposalTextChecker.Check(input, null, null);

        Assert.Equal(input, checkedText.Text);
        Assert.Equal(2, Assert.Single(checkedText.Findings).Line);

        // Multiple inserted blank lines above a finding subtract each inserted line.
        var remapped = ProposalTextChecker.RemapLines(
            [new SIL.Motif.Contract.Responses.TextFinding("x", 6, 1, "m"), new SIL.Motif.Contract.Responses.TextFinding("x", 3, 1, "m"), new SIL.Motif.Contract.Responses.TextFinding("x", 1, 1, "m")],
            [2, 5]);
        Assert.Equal([4, 2, 1], remapped.Select(finding => finding.Line).ToArray());
    }
}
