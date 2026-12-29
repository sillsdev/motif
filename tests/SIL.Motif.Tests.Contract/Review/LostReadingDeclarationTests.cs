using System.Text.Json;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

public sealed class LostReadingDeclarationTests
{
    [Fact]
    public void AnErrorNamesTheLineAsTheFileNumbersIt()
    {
        var error = LostReadingCauses.Parse(["", "walked\tmeant", "", "talked"]).Error;

        Assert.StartsWith("--expect-lost-reading line 4:", error, StringComparison.Ordinal);
    }

    [Fact]
    public void OneCauseWithTwoReasonsIsRefusedNamingBothLines()
    {
        var error = LostReadingCauses.Parse(["@entry:x\tmerged", "", "@entry:x\tdeleted"]).Error;

        Assert.StartsWith("--expect-lost-reading lines 1 and 3:", error, StringComparison.Ordinal);
        Assert.Null(LostReadingCauses.Parse(["@entry:x\tmerged", "@entry:x\tmerged"]).Error);
    }
}
