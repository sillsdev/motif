using SIL.Motif.Worker.Runtime.Review;
using Xunit;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class LaterDeclarationWordTests
{
    [Fact]
    public void ADeclaredWordIsKeyedDecomposedAndKeepsItsCase()
    {
        Assert.Equal(["a\u0301lpha"], LaterDeclarations.Words(["\u00e1lpha\treason", "a\u0301lpha"]));
        Assert.Contains("a\u0301lpha", new HashSet<string>(["\u00e1lpha"], LaterDeclarations.SameWord));
        Assert.DoesNotContain("\u00c1lpha", new HashSet<string>(["\u00e1lpha"], LaterDeclarations.SameWord));
    }
}
