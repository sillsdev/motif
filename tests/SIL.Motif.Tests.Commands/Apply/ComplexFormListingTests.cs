using System.Collections.ObjectModel;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Apply;

public sealed class ComplexFormListingTests
{
    [Theory]
    [InlineData("", "ab", 0)]
    [InlineData("a", "a", 0)]
    [InlineData("a", "ab", 0)]
    [InlineData("b", "ab", 1)]
    [InlineData("ab", "a", 1)]
    [InlineData("a", "", 1)]
    public void AListThatAlreadyBeginsAsWantedIsNotEmptiedFirst(string held, string wanted, int emptied)
    {
        var listed = new Listed(held);

        ComplexFormRefCreateHandler.ListExactly(listed, wanted.ToList());

        Assert.Equal(wanted, string.Concat(listed));
        Assert.Equal(emptied, listed.Emptied);
    }

    private sealed class Listed(string held) : Collection<char>(held.ToList())
    {
        public int Emptied { get; private set; }

        protected override void ClearItems()
        {
            Emptied++;
            base.ClearItems();
        }
    }
}
