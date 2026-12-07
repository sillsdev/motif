using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class WordWorkQueryTests : IDisposable
{
    private readonly string _grammar = Path.Combine(Path.GetTempPath(), "word-work-" + Guid.NewGuid().ToString("N") + ".fwdata");

    public WordWorkQueryTests() => File.WriteAllText(_grammar, "x");

    public void Dispose() => File.Delete(_grammar);

    // One compound rule holds 106 percent of a 20,000,000 limit.
    private const string CompoundCosts =
        "{\"topN\":25,\"objectCount\":3,\"workSteps\":21200000,\"attributedWorkSteps\":21000000,\"unattributedWorkSteps\":200000," +
        "\"stopped\":true,\"reproducible\":true,\"objects\":[" +
        "{\"kind\":\"morphRule\",\"key\":\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"label\":\"N+V compound\",\"stratum\":\"Main\",\"direction\":\"analysis\",\"work_steps\":20000000,\"attempts\":9,\"outputs\":0,\"selfElapsedNs\":null}," +
        "{\"kind\":\"morphRule\",\"key\":\"mrAcc\",\"label\":\"accusative\",\"stratum\":\"Main\",\"direction\":\"analysis\",\"work_steps\":900000,\"attempts\":40,\"outputs\":2,\"selfElapsedNs\":null}," +
        "{\"kind\":\"lexEntry\",\"key\":\"e1\",\"label\":\"root\",\"stratum\":null,\"direction\":\"synthesis\",\"work_steps\":100000,\"attempts\":5,\"outputs\":1,\"selfElapsedNs\":12}]}";

    private static PanGlossOutcome Printed(string costs) =>
        new PanGlossOutcome.Completed("w\tsig\nruleCosts:\t" + costs + "\n", string.Empty, TimeSpan.Zero);

    private static ResolvedWorkLimit Limit() => new(new ParserWorkLimit(20_000_000), "frozen by Trial job j1");

    [Fact]
    public void TheCostliestObjectIsNamedWithItsShareAndTheLimitTheParseRanUnder()
    {
        var invoker = new FakeInvoker { Respond = _ => Printed(CompoundCosts) };

        var outcome = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None);

        var request = Assert.IsType<PanGlossRequest.RuleCosts>(Assert.Single(invoker.Requests).Request);
        Assert.Equal(WordWorkQuery.ObjectsListed, request.TopObjects);
        Assert.Equal(20_000_000, request.ParserWorkLimit!.Work);
        var response = outcome.Value!;
        Assert.Equal("N+V compound", response.Objects[0].Name);
        Assert.Equal(20_000_000, response.Objects[0].ParserWork);
        Assert.Equal(0.9434, response.Objects[0].ShareOfWork);
        Assert.Equal(21_200_000, response.ParserWork);
        Assert.Equal(200_000, response.UnattributedWork);
        Assert.True(response.Stopped);
        Assert.Equal("20,000,000 work units (frozen by Trial job j1)", response.WorkLimit);
        Assert.Contains(response.Notes, note => note.Contains("106% of the work limit", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAuthoredKeyBecomesACanonicalIdAndAnyOtherKeyIsMarkedUnmapped()
    {
        var invoker = new FakeInvoker { Respond = _ => Printed(CompoundCosts) };

        var objects = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None).Value!.Objects;

        Assert.Equal(CanonicalId.FromGuid(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")).ToString(), objects[0].Id);
        Assert.Equal(22, objects[0].Id!.Length);
        Assert.Null(objects[1].Id);
        Assert.Equal("mrAcc", objects[1].ParserKey);
    }

    [Fact]
    public void ACapitalisedWordIsReadAgainInLowercaseAndTheSecondReadIsShown()
    {
        var invoker = new FakeInvoker { Respond = _ => Printed(CompoundCosts) };

        var response = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "Word", "baseline", Limit(), CancellationToken.None,
            text => text == "Word" ? "word" : null).Value!;

        Assert.Equal(["Word", "word"], invoker.Requests.Select(item => ((PanGlossRequest.RuleCosts)item.Request).Word));
        Assert.Equal("word", response.Lowercase!.Word);
    }

    [Fact]
    public void AWordWithNoLowercaseFormIsReadOnce()
    {
        var invoker = new FakeInvoker { Respond = _ => Printed(CompoundCosts) };

        var response = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None, _ => null).Value!;

        Assert.Single(invoker.Requests);
        Assert.Null(response.Lowercase);
    }

    [Fact]
    public void ACutListSaysHowManyObjectsReservedWork()
    {
        var costs = CompoundCosts.Replace("\"objectCount\":3", "\"objectCount\":40", StringComparison.Ordinal);
        var invoker = new FakeInvoker { Respond = _ => Printed(costs) };

        var response = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None).Value!;

        Assert.Equal(40, response.ObjectCount);
        Assert.Contains("3 of 40 objects are listed.", response.Notes);
    }

    [Fact]
    public void ATimedOutParseSaysItsFiguresAreNotReproducible()
    {
        var costs = CompoundCosts.Replace("\"reproducible\":true", "\"reproducible\":false", StringComparison.Ordinal);
        var invoker = new FakeInvoker { Respond = _ => Printed(costs) };

        var response = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None).Value!;

        Assert.False(response.Reproducible);
        Assert.Contains(response.Notes, note => note.Contains("depend on how fast this computer ran", StringComparison.Ordinal));
    }

    [Fact]
    public void OutputWithoutARuleCostsLineIsRefusedAsUnreadable()
    {
        var invoker = new FakeInvoker { Respond = _ => new PanGlossOutcome.Completed("w\tsig\n", string.Empty, TimeSpan.Zero) };

        var outcome = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None);

        Assert.Equal(RefusalCodes.ExplainMalformed, outcome.Refusal!.Code);
    }

    [Fact]
    public void AParserWithoutTheFlagIsRefusedAsUnavailable()
    {
        var invoker = new FakeInvoker { Respond = _ => new PanGlossOutcome.Unavailable("no parse --rule-costs") };

        var outcome = WordWorkQuery.Run(invoker, _grammar, "p.fwdata", "w", "baseline", Limit(), CancellationToken.None);

        Assert.Equal(RefusalCodes.WordTraceParserUnavailable, outcome.Refusal!.Code);
    }

    [Theory]
    [InlineData("", "baseline", RefusalCodes.ExplainPathsInvalid)]
    [InlineData("w", "not-an-id", RefusalCodes.ExplainPathsUnsupported)]
    public void ABadWordOrProposalIdIsRefusedBeforeTheParserRuns(string word, string at, string code)
    {
        var outcome = WordWorkQuery.Check(word, at);

        Assert.Equal(code, outcome!.Refusal!.Code);
    }
}
