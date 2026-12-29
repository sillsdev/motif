using SIL.Motif.Contract.Commands;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class RemovedIdsFactTests
{
    [Fact]
    public void TheIdsFactHoldsEveryIdHoweverLong()
    {
        var ids = new string('a', RefusalText.JsonLimit + 1);

        var facts = RefusalText.Bound(new Dictionary<string, string> { ["ids"] = ids });

        Assert.Equal(ids, facts["ids"]);
    }
}
