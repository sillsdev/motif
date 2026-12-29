using SIL.Motif.Commands.Decisions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class AppliedParagraphsTests
{
    [Fact]
    public void FindingEveryHeldRowsParagraphLooksOnlyInTheTextsOfItsSource()
    {
        const int rows = 20_000;
        var paragraphs = new Dictionary<CanonicalId, AppliedParagraph>(CanonicalId.ByGuid);
        var keys = Enumerable.Range(0, rows).Select(row => $"row{row}").ToArray();
        for (var row = 0; row < rows; row++)
        {
            var text = MotifTextComposer.TextIdentity("LST", row / 2000 + 1);
            paragraphs[MotifTextComposer.ParagraphIdentity(text, keys[row])] = new(text, null!);
        }
        var applied = new AppliedParagraphs(paragraphs);

        Assert.All(keys, key => Assert.NotNull(applied.Of("LST", key)));
        Assert.Null(applied.Of("SEC", "row0"));
        Assert.InRange(applied.Looked, rows, rows * 10);
    }
}
