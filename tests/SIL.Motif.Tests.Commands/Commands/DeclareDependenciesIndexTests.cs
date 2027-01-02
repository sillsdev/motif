using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class DeclareDependenciesIndexTests
{
    /// <summary>The original algorithm: every step scans the whole staged list.</summary>
    private static OperationEnvelope[] Reference(JsonElement input, IReadOnlyList<OperationEnvelope> operations,
        IReadOnlyList<OperationEnvelope> staged)
    {
        var authoredReferences = new HashSet<Guid>();
        ProposalCommands.CollectIds(input, authoredReferences);
        var byId = staged.ToDictionary(prior => prior.OperationId);
        // Every proper ancestor of any candidate, by a full walk.
        HashSet<CanonicalId> Implied(IEnumerable<CanonicalId> candidates)
        {
            var implied = new HashSet<CanonicalId>();
            var open = new Stack<CanonicalId>(candidates.SelectMany(id => byId[id].DependsOn).Select(on => on.OperationId));
            while (open.Count > 0)
            {
                var next = open.Pop();
                if (!byId.TryGetValue(next, out var prior) || !implied.Add(next)) continue;
                foreach (var parent in prior.DependsOn) open.Push(parent.OperationId);
            }
            return implied;
        }
        return operations.Select(operation =>
        {
            var references = new HashSet<Guid>(authoredReferences);
            if (operation.Target is { } target) references.Add(target.ToGuid());
            if (operation.Placement?.After is { } left) references.Add(left.ToGuid());
            if (operation.Placement?.Before is { } right) references.Add(right.ToGuid());
            if (operation.After is { } after) ProposalCommands.CollectIds(after, references);
            var creators = staged.Where(prior => prior.EntityId is { } created && references.Contains(created.ToGuid()))
                .Select(prior => prior.OperationId).ToArray();
            var editors = staged.Where(prior => prior.Target is { } modified && references.Contains(modified.ToGuid()))
                .Select(prior => prior.OperationId).Except(creators).ToArray();
            var dependencies = operation.DependsOn.Select(dependency => dependency.OperationId)
                .Concat(creators)
                .Concat(editors.Except(Implied(creators.Concat(editors))))
                .Distinct().Select(id => new OperationDependency(id)).ToArray();
            return new OperationEnvelope(operation.OperationId, operation.Kind, operation.EntityId,
                operation.Target, operation.After, operation.Placement, dependencies, rationale: operation.Rationale);
        }).ToArray();
    }

    [Fact]
    public void AnIndexKeptAcrossStepsDeclaresTheDependenciesAFullRebuildDeclares()
    {
        var pool = Enumerable.Range(0, 8).Select(_ => CanonicalId.Mint()).ToArray();
        var random = new Random(20261021);
        CanonicalId Pick() => pool[random.Next(pool.Length)];
        var retained = Enumerable.Range(0, 5).Select(_ => new OperationEnvelope(CanonicalId.Mint(),
            LexicalSenseOperationKinds.SetGloss, target: Pick(),
            after: JsonSerializer.SerializeToElement(new { ws = "en", text = "t" }))).ToList();
        var staged = new List<OperationEnvelope>(retained);
        var index = new ProposalCommands.StagedDependencyIndex(retained);

        var withDependencies = 0;
        for (var step = 0; step < 60; step++)
        {
            var input = JsonSerializer.SerializeToElement(new { target = Pick().Value, other = Pick().Value });
            var operations = Enumerable.Range(0, random.Next(1, 4)).Select(_ =>
            {
                var created = random.Next(3) == 0 ? Pick() : (CanonicalId?)null;
                var priorId = staged.Count > 0 && random.Next(4) == 0
                    ? new[] { new OperationDependency(staged[random.Next(staged.Count)].OperationId) }
                    : [];
                return new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
                    entityId: created, target: Pick(),
                    after: JsonSerializer.SerializeToElement(new { ws = "en", text = "t", ref1 = Pick().Value }),
                    placement: random.Next(3) == 0 ? new Placement(Pick(), Pick()) : null, dependsOn: priorId);
            }).ToArray();

            var expected = Reference(input, operations, staged);
            var actual = ProposalCommands.DeclareDependencies(input, operations, index);

            Assert.Equal(expected.Select(Describe), actual.Select(Describe));
            withDependencies += actual.Count(operation => operation.DependsOn.Count > 0);
            staged.AddRange(actual);
            index.Add(actual);
        }
        Assert.True(withDependencies > 60, $"Only {withDependencies} operations declared dependencies.");
    }

    private static string Describe(OperationEnvelope operation) => operation.OperationId.Value + ":" +
        string.Join(",", operation.DependsOn.Select(dependency => dependency.OperationId.Value));

    [Fact]
    public void ApprovalsOfOneSourceWaitOnTheSourcesOtherEditsButNotOnEachOther()
    {
        var source = CanonicalId.Mint();
        var none = JsonSerializer.SerializeToElement(new { });
        OperationEnvelope Approve(string anchor) => new(CanonicalId.Mint(), ScriptureApprovalOperationKinds.Approve,
            target: source, after: JsonSerializer.SerializeToElement(new { passage = "MAT 1", anchor }));
        OperationEnvelope Rename() => new(CanonicalId.Mint(), ScriptureSourceOperationKinds.SetName, target: source,
            after: JsonSerializer.SerializeToElement(new { name = "World English Bible" }));
        var rename = Rename();
        var index = new ProposalCommands.StagedDependencyIndex([rename]);

        var first = Assert.Single(ProposalCommands.DeclareDependencies(none, [Approve("MAT 1:1#1")], index));
        index.Add([first]);
        var second = Assert.Single(ProposalCommands.DeclareDependencies(none, [Approve("MAT 1:1#2")], index));
        index.Add([second]);
        var renameAgain = Assert.Single(ProposalCommands.DeclareDependencies(none, [Rename()], index));

        Assert.Equal([rename.OperationId], first.DependsOn.Select(dependency => dependency.OperationId));
        Assert.Equal([rename.OperationId], second.DependsOn.Select(dependency => dependency.OperationId));
        Assert.Equal([first.OperationId, second.OperationId],
            renameAgain.DependsOn.Select(dependency => dependency.OperationId).OrderBy(id => id == second.OperationId));
    }

    [Fact]
    public void CreateEntriesInOneLexDbWaitOnTheLexDbsOtherEditsButNotOnEachOther()
    {
        var lexDb = CanonicalId.Mint();
        var none = JsonSerializer.SerializeToElement(new { });
        OperationEnvelope CreateEntry(CanonicalId entry) => new(CanonicalId.Mint(), "lexical/lexDb/createEntries",
            entityId: entry, target: lexDb, after: none);
        OperationEnvelope EditLexDb() => new(CanonicalId.Mint(), "lexical/lexDb/setDescription",
            target: lexDb, after: JsonSerializer.SerializeToElement(new { ws = "en", text = "lexicon" }));
        var editLexDb = EditLexDb();
        var index = new ProposalCommands.StagedDependencyIndex([editLexDb]);

        var first = Assert.Single(ProposalCommands.DeclareDependencies(none, [CreateEntry(CanonicalId.Mint())], index));
        index.Add([first]);
        var second = Assert.Single(ProposalCommands.DeclareDependencies(none, [CreateEntry(CanonicalId.Mint())], index));
        index.Add([second]);
        var editAgain = Assert.Single(ProposalCommands.DeclareDependencies(none, [EditLexDb()], index));

        Assert.Equal([editLexDb.OperationId], first.DependsOn.Select(dependency => dependency.OperationId));
        Assert.Equal([editLexDb.OperationId], second.DependsOn.Select(dependency => dependency.OperationId));
        Assert.Equal([first.OperationId, second.OperationId],
            editAgain.DependsOn.Select(dependency => dependency.OperationId).OrderBy(id => id == second.OperationId));
    }

    [Fact]
    public void ScopeToOperationPreventsWholeInputCrossDependenciesAndIncludesExtraReferences()
    {
        var entryA = CanonicalId.Mint();
        var entryB = CanonicalId.Mint();
        var refA = CanonicalId.Mint();
        var createA = new OperationEnvelope(CanonicalId.Mint(), "lexical/lexDb/createEntries", entityId: entryA);
        var createB = new OperationEnvelope(CanonicalId.Mint(), "lexical/lexDb/createEntries", entityId: entryB);
        var index = new ProposalCommands.StagedDependencyIndex([createA, createB]);
        var batchInput = JsonSerializer.SerializeToElement(new
        {
            entries = new[] { new { entry = entryA.Value }, new { entry = entryB.Value } },
        });
        var editRefA = new OperationEnvelope(CanonicalId.Mint(), "lexical/variantLink/set", target: refA,
            after: JsonSerializer.SerializeToElement(new { component = CanonicalId.Mint().Value }));

        var scoped = Assert.Single(ProposalCommands.DeclareDependencies(batchInput, [editRefA], index,
            scopeToOperation: true, extraReferences: _ => [entryA.ToGuid()]));
        Assert.Equal([createA.OperationId], scoped.DependsOn.Select(dependency => dependency.OperationId));

        var unscoped = Assert.Single(ProposalCommands.DeclareDependencies(batchInput, [editRefA], index));
        Assert.Equal(2, unscoped.DependsOn.Count);
    }

    [Fact]
    public void ClearingDependenciesForDeletedAffixProcessMatchAFullScanInStagedOrder()
    {
        var entryA = CanonicalId.Mint();
        var entryB = CanonicalId.Mint();
        var memberOne = CanonicalId.Mint();
        var memberTwo = CanonicalId.Mint();
        var unrelated = CanonicalId.Mint();
        var priorRefOne = new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
            target: unrelated, after: JsonSerializer.SerializeToElement(new { ws = "en", form = memberOne.Value }));
        var priorDeleteSameEntry = new OperationEnvelope(CanonicalId.Mint(), AffixProcessDeleteOperationKinds.Delete,
            target: entryA, after: JsonSerializer.SerializeToElement(new { entry = entryA.Value, members = new[] { unrelated.Value } }));
        var priorRefTwo = new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
            target: unrelated, after: JsonSerializer.SerializeToElement(new { ws = "en", form = memberTwo.Value }));
        var priorOtherEntry = new OperationEnvelope(CanonicalId.Mint(), AffixProcessDeleteOperationKinds.Delete,
            target: entryB, after: JsonSerializer.SerializeToElement(new { entry = entryB.Value, members = new[] { unrelated.Value } }));
        var index = new ProposalCommands.StagedDependencyIndex([priorRefOne, priorDeleteSameEntry]);
        index.Add([priorRefTwo, priorOtherEntry]);

        var delete = new OperationEnvelope(CanonicalId.Mint(), AffixProcessDeleteOperationKinds.Delete,
            target: entryA, after: JsonSerializer.SerializeToElement(new
            {
                entry = entryA.Value,
                members = new[] { memberOne.Value, memberTwo.Value },
            }));
        var declared = Assert.Single(ProposalCommands.DeclareDependencies(JsonSerializer.SerializeToElement(new { }),
            [delete], index));

        Assert.Equal(
            [priorRefOne.OperationId, priorDeleteSameEntry.OperationId, priorRefTwo.OperationId],
            declared.DependsOn.Select(dependency => dependency.OperationId).ToArray());

        // A second delete added incrementally must also observe the earlier delete of the same entry.
        index.Add([declared]);
        var followUp = new OperationEnvelope(CanonicalId.Mint(), AffixProcessDeleteOperationKinds.Delete,
            target: entryA, after: JsonSerializer.SerializeToElement(new { entry = entryA.Value, members = Array.Empty<string>() }));
        var declaredFollowUp = Assert.Single(ProposalCommands.DeclareDependencies(JsonSerializer.SerializeToElement(new { }),
            [followUp], index));
        Assert.Equal(
            [priorDeleteSameEntry.OperationId, declared.OperationId],
            declaredFollowUp.DependsOn.Select(dependency => dependency.OperationId).ToArray());
    }

    private static OperationEnvelope Gloss(CanonicalId id, CanonicalId target, params CanonicalId[] on) => new(id,
        LexicalSenseOperationKinds.SetGloss, target: target,
        after: JsonSerializer.SerializeToElement(new { ws = "en", text = "t" }),
        dependsOn: on.Select(waited => new OperationDependency(waited)).ToArray());

    // An edited Draft may hold an operation that waits on a later one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADraftThatWaitsForwardsDeclaresWhatAFullWalkDeclares(bool stagedInTwoCalls)
    {
        var sense = CanonicalId.Mint();
        var first = CanonicalId.Mint();
        var second = CanonicalId.Mint();
        OperationEnvelope[] retained = [Gloss(first, sense, second), Gloss(second, sense)];
        var index = new ProposalCommands.StagedDependencyIndex(stagedInTwoCalls ? retained[..1] : retained);
        if (stagedInTwoCalls) index.Add(retained[1..]);
        var none = JsonSerializer.SerializeToElement(new { });
        OperationEnvelope[] added = [Gloss(CanonicalId.Mint(), sense)];

        var actual = Assert.Single(ProposalCommands.DeclareDependencies(none, added, index));

        Assert.Equal(Describe(Reference(none, added, retained)[0]), Describe(actual));
        Assert.Equal([first], actual.DependsOn.Select(dependency => dependency.OperationId));
    }

    // Each step names an older link and the newest operation, so each asks a new question down the whole chain.
    [Fact]
    public void RememberedAncestryStaysWithinAMultipleOfTheOperations()
    {
        const int links = 2000;
        var targets = Enumerable.Range(0, links).Select(_ => CanonicalId.Mint()).ToArray();
        var ids = Enumerable.Range(0, links).Select(_ => CanonicalId.Mint()).ToArray();
        var made = CanonicalId.Mint();
        var chain = Enumerable.Range(0, links)
            .Select(i => Gloss(ids[i], targets[i], i == 0 ? [] : [ids[i - 1]]))
            .Append(new OperationEnvelope(CanonicalId.Mint(), "lexical/lexDb/createEntries", entityId: made,
                dependsOn: [new OperationDependency(ids[^1])]))
            .ToArray();
        var index = new ProposalCommands.StagedDependencyIndex(chain);

        for (var link = 0; link < 200; link++)
        {
            var input = JsonSerializer.SerializeToElement(new { entry = targets[link].Value, members = new[] { made.Value } });
            OperationEnvelope[] added = [Gloss(CanonicalId.Mint(), CanonicalId.Mint())];
            var actual = Assert.Single(ProposalCommands.DeclareDependencies(input, added, index));
            Assert.Equal([chain[^1].OperationId], actual.DependsOn.Select(dependency => dependency.OperationId));
            Assert.InRange(index.RememberedAnswers, 1, 12 * index.Operations.Count);
        }
    }
}
