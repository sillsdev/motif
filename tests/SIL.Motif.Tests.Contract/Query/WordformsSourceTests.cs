using SIL.Motif.Contract.Query;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

public sealed class WordformsSourceTests
{
    [Fact]
    public void TheWordformsSourceHasItsColumnsAndANumericOccurrenceCount()
    {
        Assert.Contains(QuerySources.Wordforms, QuerySources.All);
        var columns = QuerySources.Columns(QuerySources.Wordforms).ToDictionary(column => column.Name, column => column.Type);
        Assert.Equal(["form", "id", "intended-form", "note", "spelling-status", "tokens"], columns.Keys);
        Assert.Equal("numeric", columns["tokens"]);
    }

    [Fact]
    public void AVariantWithSeveralTypesCountsInEachAndOneWithNoneIsUntypedInTheGroups()
    {
        QueryForm Row(string id, string types) => new(id, id, "kaon", "variant", "e", "stem", types, [], []);
        var result = FormQuery.Run(new QueryRecord(QuerySources.Forms, [new("kind", "is", "variant")], ["variant-type"]),
            [Row("a", "Spelling Variant"), Row("b", "Dialectal Variant; Spelling Variant"), Row("c", "untyped")], []);
        var counts = result.Groups.ToDictionary(group => group.Key[0], group => group.Count);
        Assert.Equal(new Dictionary<string, int> { ["Spelling Variant"] = 2, ["Dialectal Variant"] = 1, ["untyped"] = 1 }, counts);
    }
}
