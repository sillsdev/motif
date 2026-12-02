using SIL.Motif.Contract.Ids;
using Xunit;

namespace SIL.Motif.Tests.Contract;

public sealed class DerivedIdScopeTests
{
    private static string[] Mints(string key, int count)
    {
        using (DerivedIdScope.Begin(key)) return Enumerable.Range(0, count).Select(_ => CanonicalId.Mint().Value).ToArray();
    }

    [Fact]
    public void ASameKeyGivesTheSameSequenceAndADifferentKeyAnotherOne()
    {
        Assert.Equal(Mints("k", 3), Mints("k", 3));
        Assert.Equal(3, Mints("k", 3).Distinct().Count());
        Assert.Empty(Mints("k", 3).Intersect(Mints("other", 3)));
    }

    [Fact]
    public void AfterDisposeMintingIsRandomAgain()
    {
        var inside = Mints("k", 2);
        var after = Enumerable.Range(0, 4).Select(_ => CanonicalId.Mint().Value).ToArray();

        Assert.Equal(4, after.Distinct().Count());
        Assert.Empty(after.Intersect(inside));
        var derivedNext = Enumerable.Range(0, 6).Select(position => DerivedId.Derive("scoped-mint", "k",
            position.ToString(System.Globalization.CultureInfo.InvariantCulture)).Value).ToHashSet();
        Assert.Empty(after.Intersect(derivedNext));
    }

    [Fact]
    public void ATakenIdIsRederivedWithASaltAndTheSameWayEveryTime()
    {
        string[] Salted()
        {
            var taken = Mints("k", 1)[0];
            using (DerivedIdScope.Begin("k", id => id.Value == taken))
                return [taken, CanonicalId.Mint().Value, CanonicalId.Mint().Value];
        }

        var first = Salted();
        Assert.Equal(first, Salted());
        Assert.NotEqual(first[0], first[1]);
        Assert.Equal(3, first.Distinct().Count());
    }

    [Fact]
    public void SaltingDoesNotShiftTheCounter()
    {
        var plain = Mints("k", 3);
        string[] salted;
        using (DerivedIdScope.Begin("k", id => id.Value == plain[0]))
            salted = Enumerable.Range(0, 3).Select(_ => CanonicalId.Mint().Value).ToArray();

        Assert.NotEqual(plain[0], salted[0]);
        Assert.Equal(plain[1], salted[1]);
        Assert.Equal(plain[2], salted[2]);
    }

    [Fact]
    public void AnIdThatStaysTakenIsRefusedPlainlyPastTheBound()
    {
        using (DerivedIdScope.Begin("k", _ => true))
        {
            var refusal = Assert.Throws<InvalidOperationException>(() => CanonicalId.Mint());
            Assert.Equal(DerivedIdScope.SaltRefusal, refusal.Message);
        }
        using (DerivedIdScope.Begin("k", _ => true)) Assert.Throws<InvalidOperationException>(() => CanonicalId.Mint());
        Assert.NotEqual(CanonicalId.Mint(), CanonicalId.Mint());
    }

    [Fact]
    public void ANestedScopeRestoresTheOuterOne()
    {
        string outerSecond;
        using (DerivedIdScope.Begin("outer"))
        {
            CanonicalId.Mint();
            using (DerivedIdScope.Begin("inner")) CanonicalId.Mint();
            outerSecond = CanonicalId.Mint().Value;
        }

        Assert.Equal(Mints("outer", 2)[1], outerSecond);
    }

    [Fact]
    public async Task AFlowStartedBeforeTheScopeNeverSeesIt()
    {
        var gate = new TaskCompletionSource();
        var other = Task.Run(async () =>
        {
            await gate.Task;
            return new[] { CanonicalId.Mint().Value, CanonicalId.Mint().Value };
        });
        string[] inside;
        using (DerivedIdScope.Begin("k"))
        {
            gate.SetResult();
            inside = [CanonicalId.Mint().Value, CanonicalId.Mint().Value];
        }

        Assert.Equal(Mints("k", 2), inside);
        Assert.Empty((await other).Intersect(inside));
    }
}
