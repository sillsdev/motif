using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Unknown <c>--at</c> values refuse cleanly across <c>query entries</c>, <c>senses</c>, <c>msas</c> and <c>words</c> (#2842).</summary>
public sealed class QueryAtValidationTests
{
    [Theory]
    [InlineData("entries")]
    [InlineData("senses")]
    [InlineData("msas")]
    public void SubjectQueriesRefuseUnknownAtWithoutInternalError(string subject)
    {
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest("missing.fwdata", subject, At: "nosuchdraft", Limit: 1),
            TestActors.Person);

        Assert.False(outcome.Succeeded);
        var refusal = outcome.Refusal!;
        Assert.Equal(RefusalCodes.QueryStateUnavailable, refusal.Code);
        Assert.Contains("'nosuchdraft' is not a Proposal id", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("baseline", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("a Proposal id", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("file:<fwdata>", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("draft:<name> is not taken here", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("characters long", refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("senses")]
    [InlineData("msas")]
    public void SubjectQueriesRefuseDraftAtNamingProposalIdAlternative(string subject)
    {
        var outcome = SubjectQueryCommand.Run(
            new SubjectQueryRequest("missing.fwdata", subject, At: "draft:my-draft", Limit: 1),
            TestActors.Person);

        Assert.False(outcome.Succeeded);
        var refusal = outcome.Refusal!;
        Assert.Equal(RefusalCodes.QueryStateInvalid, refusal.Code);
        Assert.Contains("draft", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Proposal id", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryStateProposalValidationNamesAcceptedFormsForWords()
    {
        QueryStateKind[] wordsAt =
        [
            QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.Draft,
            QueryStateKind.Trial, QueryStateKind.File, QueryStateKind.Retire,
        ];
        var parsed = QueryState.TryParse("at", "nosuchdraft", wordsAt, "next", out var state, out _);
        Assert.True(parsed);
        Assert.False(QueryState.TryValidateProposalId("at", state!, wordsAt, out var refusal));
        Assert.Equal(RefusalCodes.QueryStateUnavailable, refusal!.Code);
        Assert.Equal(
            "'nosuchdraft' is not a Proposal id; --at takes baseline, a Proposal id, draft:<name>, trial:<jobId>, file:<fwdata> or retire:<ids>.",
            refusal.Message);
    }
}
