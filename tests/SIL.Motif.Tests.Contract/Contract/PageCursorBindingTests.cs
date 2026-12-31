using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class PageCursorBindingTests
{
    private static string Key(params (string Name, string Value)[] arguments) =>
        PageCursorBinding.KeyOf("list", arguments.Select(a => KeyValuePair.Create(a.Name, a.Value)));

    [Fact]
    public void PagingAndOutputArgumentsAndTheirOrderDoNotChangeTheQuery() =>
        Assert.Equal(Key(("where", "a"), ("sort", "b")),
            Key(("sort", "b"), ("cursor", "c"), ("limit", "3"), ("json", "true"), ("out", "f"), ("force", "true"), ("where", "a")));

    [Fact]
    public void HowMuchOfARowIsPrintedDoesNotChangeTheQueryButAnotherDetailViewDoes()
    {
        Assert.Equal(Key(("where", "a")), Key(("where", "a"), ("detail", "concise")));
        Assert.Equal(Key(("where", "a")), Key(("where", "a"), ("detail", "detailed")));
        Assert.NotEqual(Key(("where", "a")), Key(("where", "a"), ("detail", "passages")));
    }

    [Fact]
    public void RepeatedArgumentsAreASet()
    {
        Assert.Equal(Key(("where", "a"), ("where", "b")), Key(("where", "b"), ("where", "a")));
        Assert.NotEqual(Key(("where", "a"), ("where", "b")), Key(("where", "c"), ("where", "b")));
        Assert.NotEqual(Key(("where", "a"), ("where", "b")), Key(("where", "b")));
        Assert.Equal(Key(("where", "[{\"a\":1},{\"b\":2}]")), Key(("where", "[{\"b\":2},{\"a\":1}]")));
    }

    [Fact]
    public void AFalseSwitchAndAnotherUnicodeFormDoNotChangeTheQuery()
    {
        Assert.Equal(Key(("where", "a")), Key(("where", "a"), ("fold_case", "false")));
        Assert.Equal(Key(("where", "\u00e9")), Key(("where", "e\u0301")));
    }

    [Fact]
    public void ACursorBoundToTwoQueriesFollowsEitherAndNoOther()
    {
        var (first, second) = (Key(("where", "a")), Key(("where", "b")));
        string cursor;
        using (PageCursorBinding.Begin(first))
        using (PageCursorBinding.Also(second))
            cursor = ResultPaging.Cursor(25);

        Assert.True(PageCursorBinding.Matches(cursor, first));
        Assert.True(PageCursorBinding.Matches(cursor, second));
        Assert.False(PageCursorBinding.Matches(cursor, Key(("where", "c"))));
    }

    [Fact]
    public void ABoundCursorFollowsOnlyItsOwnQueryAndStillNamesItsOffset()
    {
        var own = Key(("where", "a"));
        string plain, stamped;
        using (PageCursorBinding.Begin(own))
            (plain, stamped) = (ResultPaging.Cursor(25), ResultPaging.StampedCursor(25, "mark"));

        foreach (var cursor in new[] { plain, stamped })
        {
            Assert.True(PageCursorBinding.Matches(cursor, own));
            Assert.False(PageCursorBinding.Matches(cursor, Key(("where", "b"))));
            Assert.True(ResultPaging.TryOffset(cursor, out var offset));
            Assert.Equal(25, offset);
        }
        Assert.Equal("mark", ResultPaging.StampOf(stamped));
        Assert.False(PageCursorBinding.Matches(ResultPaging.Cursor(25), own));
    }

    [Fact]
    public void ACursorThatSkipsNothingBelongsToEveryQuery()
    {
        using var bound = PageCursorBinding.Begin(Key(("where", "a")));
        Assert.True(PageCursorBinding.Matches(ResultPaging.Cursor(0), Key(("where", "b"))));
    }
}
