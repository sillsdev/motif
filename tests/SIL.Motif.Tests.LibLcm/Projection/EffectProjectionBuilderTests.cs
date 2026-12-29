using SIL.Motif.Contract.Responses;
using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Projection;

public sealed class EffectProjectionBuilderTests
{
    [Fact]
    public void AnOccurrencesApprovalLinksToTheOperationAtThatOccurrenceNotEveryApprovalOfTheSource()
    {
        var source = CanonicalId.Mint();
        OperationEnvelope Approve(string anchor) => new(CanonicalId.Mint(), "scripture/source/approveOccurrence",
            target: source, after: System.Text.Json.JsonSerializer.SerializeToElement(new { passage = "MAT 1", anchor }));
        ExpectedEffect Effect(string anchor) => new(source, "scripture/source/occurrenceApproval",
            new Dictionary<string, string>(), new Dictionary<string, string> { ["analysis"] = "a" },
            System.Text.Json.JsonSerializer.SerializeToElement(new { anchor }));
        var first = Approve("MAT 1:1#1");
        var second = Approve("MAT 1:1#2");
        var proposal = new Proposal(new Dictionary<string, string> { ["scripture"] = "1.0" }, CanonicalId.Mint(), null,
            [first, second]);

        var views = EffectProjectionBuilder.Build([Effect("MAT 1:1#1"), Effect("MAT 1:1#2")], proposal);

        Assert.Equal([first.OperationId.Value], views[0].OperationIds);
        Assert.Equal([second.OperationId.Value], views[1].OperationIds);
    }

    [Fact]
    public void LinkingTheEffectsOfAnOwnerOfManyCreatesDoesLinearWork()
    {
        var (smallBytes, _) = LinkCreates(200);
        var (largeBytes, _) = LinkCreates(2_000);

        WorkBudget.AssertGrowth(smallBytes, 200, largeBytes, 2_000, "linking a created entry's effect");
    }

    [Fact]
    public void ASharedEffectLinksItsOwnCreatorAndTheOwnersOtherOperations()
    {
        var (_, checkedViews) = LinkCreates(3);

        Assert.Equal(3, checkedViews);
    }

    // One owner, one create per entry and one owner edit; each effect is checked against its two makers.
    private static (long Bytes, int Checked) LinkCreates(int count)
    {
        var owner = CanonicalId.Mint();
        var edit = new OperationEnvelope(CanonicalId.Mint(), "lexical/lexEntry/createAlternateForms", target: owner);
        var creates = Enumerable.Range(0, count).Select(_ => new OperationEnvelope(CanonicalId.Mint(),
            "lexical/lexDb/createEntry", entityId: CanonicalId.Mint(), target: owner)).ToArray();
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null,
            [.. creates, edit]);
        var effects = creates.Select(create => new ExpectedEffect(owner, "lexical/lexDb/entries",
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["entry"] = create.EntityId!.Value.Value })).ToArray();

        var (views, bytes) = WorkBudget.Measure(() => EffectProjectionBuilder.Build(effects, proposal));

        var matched = views.Zip(creates).Count(pair => pair.First.OperationIds!.SequenceEqual(
            new[] { pair.Second.OperationId.Value, edit.OperationId.Value }.Order(StringComparer.Ordinal)));
        return (bytes, matched);
    }

    [Fact]
    public void Build_KeepsOnlyChangedWritingSystems()
    {
        var id = CanonicalId.FromGuid(Guid.NewGuid());
        var effect = new ExpectedEffect(
            id,
            "lexical/sense/gloss",
            Before: new Dictionary<string, string> { ["en"] = "old", ["fr"] = "same" },
            After: new Dictionary<string, string> { ["en"] = "new", ["fr"] = "same" });

        var view = Assert.Single(EffectProjectionBuilder.Build(new[] { effect }));

        Assert.Equal(id.Value, view.CanonicalId);
        Assert.Equal("lexical/sense/gloss", view.Field);
        var change = Assert.Single(view.Changes);
        Assert.Equal("en", change.Ws);
        Assert.Equal("old", change.Before);
        Assert.Equal("new", change.After);
    }

    [Fact]
    public void Build_RepresentsAnAbsentAlternativeAsNull()
    {
        var id = CanonicalId.FromGuid(Guid.NewGuid());
        var effect = new ExpectedEffect(
            id,
            "lexical/sense/gloss",
            Before: new Dictionary<string, string>(),
            After: new Dictionary<string, string> { ["en"] = "new" });

        var view = Assert.Single(EffectProjectionBuilder.Build(new[] { effect }));
        var change = Assert.Single(view.Changes);
        Assert.Null(change.Before);
        Assert.Equal("new", change.After);
    }

    [Fact]
    public void Build_NoChangedWritingSystemsProducesAnEmptyChangeList()
    {
        var id = CanonicalId.FromGuid(Guid.NewGuid());
        var effect = new ExpectedEffect(
            id,
            "lexical/sense/gloss",
            Before: new Dictionary<string, string> { ["en"] = "same" },
            After: new Dictionary<string, string> { ["en"] = "same" });

        var view = Assert.Single(EffectProjectionBuilder.Build(new[] { effect }));
        Assert.Empty(view.Changes);
    }
}
