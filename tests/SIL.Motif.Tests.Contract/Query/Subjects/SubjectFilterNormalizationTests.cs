using SIL.Motif.Contract.Query.Subjects;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query.Subjects;

/// <summary>A filter on a text column matches a row whichever normalization the row and the typed value use.</summary>
public sealed class SubjectFilterNormalizationTests
{
    [Fact]
    public void ComposedAndDecomposedSpellingsOfAWordCompareEqual()
    {
        var normalize = SubjectFilterRules.Normalizer(false);
        Assert.Equal(normalize("\u010d\u00e1hci"), normalize("c\u030ca\u0301hci"));
    }
}
