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
    public void AnotherUnicodeFormDoesNotChangeTheQueryAndTheTextFalseDoes()
    {
        Assert.NotEqual(Key(("where", "a")), Key(("where", "a"), ("label", "false")));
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
    public void TheKeyIsWorkedOutOnceAndOnlyWhenACursorIsMadeOrChecked()
    {
        var evaluated = 0;
        using (PageCursorBinding.Begin(() => { evaluated++; return "key"; }))
        {
            Assert.True(PageCursorBinding.Matches(null, () => throw new InvalidOperationException()));
            ResultPaging.Cursor(0);
            Assert.Equal(0, evaluated);
            ResultPaging.Cursor(25);
            ResultPaging.Cursor(50);
        }

        Assert.Equal(1, evaluated);
    }

    [Theory]
    [InlineData("[zz")]
    [InlineData("[x")]
    public void AWhereThatOnlyLooksLikeJsonGoesInAsTyped(string where) =>
        Assert.NotEqual(Key(("where", where)), Key(("where", "[y")));

    [Fact]
    public void AValueThatCannotBeResolvedGoesInAsTyped()
    {
        var key = PageCursorBinding.KeyOf("list", [KeyValuePair.Create("project", "a")],
            _ => throw new ArgumentException("no such path"));

        Assert.Equal(Key(("project", "a")), key);
    }

    [Fact]
    public void ACursorThatSkipsNothingBelongsToEveryQuery()
    {
        using var bound = PageCursorBinding.Begin(Key(("where", "a")));
        Assert.True(PageCursorBinding.Matches(ResultPaging.Cursor(0), Key(("where", "b"))));
    }
}
