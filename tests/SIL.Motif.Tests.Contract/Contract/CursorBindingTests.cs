using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class CursorBindingTests
{
    private static string Key(params (string Name, string Value)[] arguments) =>
        CursorBinding.KeyOf("list", arguments.Select(a => KeyValuePair.Create(a.Name, a.Value)));

    [Fact]
    public void PagingAndOutputArgumentsAndTheirOrderDoNotChangeTheQuery() =>
        Assert.Equal(Key(("where", "a"), ("sort", "b")),
            Key(("sort", "b"), ("cursor", "c"), ("limit", "3"), ("json", "true"), ("out", "f"), ("force", "true"), ("where", "a")));

    [Fact]
    public void HowMuchOfARowIsPrintedDoesNotChangeTheQueryButAnotherDetailViewDoes()
    {
        Assert.Equal(Key(("where", "a")), Key(("where", "a"), ("detail", "\"concise\"")));
        Assert.Equal(Key(("where", "a")), Key(("where", "a"), ("detail", "detailed")));
        Assert.NotEqual(Key(("where", "a")), Key(("where", "a"), ("detail", "passages")));
    }

    [Fact]
    public void ABoundCursorFollowsOnlyItsOwnQueryAndStillNamesItsOffset()
    {
        var own = Key(("where", "a"));
        string plain, stamped;
        using (CursorBinding.Begin(own))
            (plain, stamped) = (ResultPaging.Cursor(25), ResultPaging.StampedCursor(25, "mark"));

        foreach (var cursor in new[] { plain, stamped })
        {
            Assert.True(CursorBinding.Matches(cursor, own));
            Assert.False(CursorBinding.Matches(cursor, Key(("where", "b"))));
            Assert.True(ResultPaging.TryOffset(cursor, out var offset));
            Assert.Equal(25, offset);
        }
        Assert.Equal("mark", ResultPaging.StampOf(stamped));
        Assert.False(CursorBinding.Matches(ResultPaging.Cursor(25), own));
    }

    [Fact]
    public void ACursorThatSkipsNothingBelongsToEveryQuery()
    {
        using var bound = CursorBinding.Begin(Key(("where", "a")));
        Assert.True(CursorBinding.Matches(ResultPaging.Cursor(0), Key(("where", "b"))));
    }
}
