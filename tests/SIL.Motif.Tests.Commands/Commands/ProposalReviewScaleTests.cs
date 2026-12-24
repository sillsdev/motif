using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

public sealed class ProposalReviewScaleTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalReviewScaleTests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void FinalizedProposalWithHalfMillionDependsOnEdges_ReviewsAccurately()
    {
        Directory.CreateDirectory(_root);
        using var fixture = new TrialsTests.ProjectFixture(_root);

        const int entryCount = 250;
        const int opsPerEntry = 4; // 1,000 created entity ops total for dependsOn
        const int batchOpCount = 500; // 500 * 1,000 = 500,000 dependsOn edges

        var operations = new List<DraftOperation>(entryCount * opsPerEntry + batchOpCount);
        var provenance = new List<JsonElement>(entryCount + 1);
        var sharedDeps = new List<string>(entryCount * opsPerEntry);
        var entryEntityIds = new List<string>(entryCount);
        var lexDbId = CanonicalId.Mint("lexDb/").Value;

        for (var i = 0; i < entryCount; i++)
        {
            var entryId = CanonicalId.Mint("lexEntry/").Value;
            entryEntityIds.Add(entryId);
            var group = new DraftOperation[opsPerEntry];
            for (var j = 0; j < opsPerEntry; j++)
            {
                var createdId = j == 0 ? entryId : CanonicalId.Mint("lexObj/").Value;
                var op = new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "lexical/lexSense/setGloss",
                    Target = j == 0 ? lexDbId : entryId,
                    EntityId = createdId,
                    DependsOn = j == 0 ? [] : [group[0].OperationId],
                    After = JsonSerializer.SerializeToElement(new { ws = "en", text = $"g{i}_{j}" })
                        .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
                };
                group[j] = op;
                operations.Add(op);
                sharedDeps.Add(op.OperationId);
            }
            provenance.Add(ProposalReviewTests.Provenance("AuthorLexicalEntry", group));
        }

        var batchOps = new DraftOperation[batchOpCount];
        for (var i = 0; i < batchOpCount; i++)
        {
            var op = new DraftOperation
            {
                OperationId = CanonicalId.Mint("operation/").Value,
                Kind = "lexical/lexEntry/appendBibliography",
                Target = entryEntityIds[i % entryCount],
                DependsOn = [.. sharedDeps],
                After = JsonSerializer.SerializeToElement(new { ws = "en", text = $"bib{i}" })
                    .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
            };
            batchOps[i] = op;
            operations.Add(op);
        }
        provenance.Add(ProposalReviewTests.Provenance("SetEntryAttribution", batchOps));

        var draft = ProposalReviewTests.Draft(operations, provenance.ToArray());
        var proposalJson = ProposalCommands.BuildProposalJson(draft);
        var intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
        var repository = new ProposalRepository(fixture.Database);
        var proposalId = CanonicalId.Parse(draft.ProposalId);
        repository.CreateDraft("scale", proposalId, JsonSerializer.Serialize(draft, ProposalReviewTests.DraftOptions),
            TestActors.Person.Identity);
        Assert.Equal(DraftFinalizationResult.Finalized,
            repository.Finalize("scale", intentDigest, proposalJson, "Scale test"));

        var sw = Stopwatch.StartNew();
        var outcome = ProposalReview.Read(fixture.Database, fixture.Project, draft.ProposalId, TestActors.Person);
        sw.Stop();

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var review = outcome.Value!;
        output.WriteLine($"ProposalJson={proposalJson.Length} bytes, Ops={operations.Count}, Edges={batchOpCount * sharedDeps.Count}, ReviewMs={sw.ElapsedMilliseconds}");
        Assert.Equal(entryCount + 1, review.Entries.Count);
        Assert.Equal(intentDigest, review.IntentDigest);
        var attribution = Assert.Single(review.Entries.OfType<GrammarChangeEntry>(),
            entry => entry.Composer == "SetEntryAttribution");
        Assert.Equal(entryCount, attribution.DependsOnEntries.Count);
        Assert.Equal(batchOpCount, attribution.OperationIds.Count);
        Assert.Matches("^sha256:[0-9a-f]{64}$", attribution.ContentDigest);
    }

    [Fact]
    public void EntryDependencies_MatchesAllEdgesAcrossLastCreatorSelfEdgeAndMultiOp()
    {
        var opA1 = OpWith("opA1", "e1", null, []);
        var opA2 = OpWith("opA2", null, "e1", ["missing-id"]); // intra-entry target -> ignored
        var opB1 = OpWith("opB1", "e1", "e1", ["opB1"]); // duplicate entityId (last creator wins) + self-edge + self dependsOn
        var opC1 = OpWith("opC1", "e2", "e1", ["opA1", "opB1", "opA2", "opA1"]); // targets last creator (B), depends on A and B
        var opD1 = OpWith("opD1", "e3", "e3", []); // self-edge only
        var opE1 = OpWith("opE1", null, "e2", ["opD1"]); // targets C, depends on D
        var ops = new[] { opA1, opA2, opB1, opC1, opD1, opE1 };
        var entries = new[]
        {
            ("entryA", new[] { "opA1", "opA2" }),
            ("entryB", new[] { "opB1" }),
            ("entryC", new[] { "opC1" }),
            ("entryD", new[] { "opD1" }),
            ("entryE", new[] { "opE1" }),
        };
        var ownerOf = entries.SelectMany(e => e.Item2.Select(id => (id, key: e.Item1)))
            .ToDictionary(pair => pair.id, pair => pair.key, StringComparer.Ordinal);
        var entryKeys = entries.Select(e => e.Item1).ToArray();

        var expected = ReferenceEntryDependencies(ops, ownerOf, entries);
        var actual = ProposalReview.EntryDependencies(ops, ownerOf, entryKeys);

        foreach (var key in entryKeys)
            Assert.Equal(expected[key], actual[key]);
    }

    [Fact]
    public void EntryDependencies_MatchesAllEdgesOnDeterministicRandomGraphs()
    {
        var rng = new Random(2228);
        for (var trial = 0; trial < 20; trial++)
        {
            var opCount = rng.Next(5, 30);
            var entryCount = rng.Next(2, 10);
            var ops = new DraftOperation[opCount];
            var opIds = Enumerable.Range(0, opCount).Select(i => $"op{i}").ToArray();
            var entityIds = Enumerable.Range(0, rng.Next(2, 10)).Select(i => $"ent{i}").ToArray();
            for (var i = 0; i < opCount; i++)
            {
                var deps = Enumerable.Range(0, rng.Next(0, 5))
                    .Select(_ => rng.Next(0, 5) == 0 ? "ext" : opIds[rng.Next(0, opCount)]).ToList();
                var entityId = rng.Next(0, 2) == 0 ? entityIds[rng.Next(0, entityIds.Length)] : null;
                var target = rng.Next(0, 2) == 0 ? entityIds[rng.Next(0, entityIds.Length)] : null;
                ops[i] = OpWith(opIds[i], entityId, target, deps);
            }

            var buckets = Enumerable.Range(0, entryCount).Select(_ => new List<string>()).ToArray();
            foreach (var id in opIds) buckets[rng.Next(0, entryCount)].Add(id);
            var entries = buckets.Select((list, idx) => ($"e{idx}", list.ToArray()))
                .Where(e => e.Item2.Length > 0).ToArray();
            var ownerOf = entries.SelectMany(e => e.Item2.Select(id => (id, key: e.Item1)))
                .ToDictionary(pair => pair.id, pair => pair.key, StringComparer.Ordinal);
            var entryKeys = entries.Select(e => e.Item1).ToArray();

            var expected = ReferenceEntryDependencies(ops, ownerOf, entries);
            var actual = ProposalReview.EntryDependencies(ops, ownerOf, entryKeys);

            foreach (var key in entryKeys)
                Assert.Equal(expected[key], actual[key]);
        }
    }

    [Fact]
    public void OrderGrammar_MatchesReferenceAcrossTieBreaksExternalDepsAndCycles()
    {
        var rng = new Random(222801);
        for (var trial = 0; trial < 30; trial++)
        {
            var count = rng.Next(1, 20);
            var position = new Dictionary<string, int>(StringComparer.Ordinal);
            var grammar = new List<ProposalReview.EntryDraft>(count);
            for (var i = 0; i < count; i++)
            {
                var opId = $"op{i}";
                position[opId] = rng.Next(0, count * 2); // intentionally includes ties
                grammar.Add(new ProposalReview.EntryDraft($"k{i}", $"Title {i}", [opId], null, "C"));
            }

            var dependsOn = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var allowCycles = trial % 2 == 0;
            for (var i = 0; i < count; i++)
            {
                var deps = new List<string>();
                for (var j = 0; j < count; j++)
                {
                    if (!allowCycles && j >= i) continue;
                    if (rng.Next(0, 4) == 0) deps.Add($"k{j}");
                }
                if (rng.Next(0, 3) == 0) deps.Add("word-entry-outside-grammar");
                dependsOn[$"k{i}"] = deps.ToArray();
            }

            var expected = ReferenceOrderGrammar(grammar, dependsOn, position).Select(e => e.Key).ToArray();
            var actual = ProposalReview.OrderGrammar(grammar, dependsOn, position).Select(e => e.Key).ToArray();

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void ContentDigest_MatchesLegacyCanonicalJsonAcrossTrickyCases()
    {
        var allPrintable = new string(Enumerable.Range(0x20, 0x7F - 0x20).Select(c => (char)c).ToArray());
        var ops = new List<DraftOperation>
        {
            new()
            {
                OperationId = "op-1",
                Kind = "lexical/lexSense/setGloss",
                EntityId = null,
                Target = null,
                Placement = null,
                DependsOn = [],
                After = new Dictionary<string, JsonElement>(),
                Extensions = null,
                Provenance = [],
            },
            new()
            {
                OperationId = "op\"\\€😀/2",
                Kind = "kind/" + allPrintable,
                EntityId = "ent\b\f\n\r\t\u0001",
                Target = "tgt/'<>&+€ɸ😀",
                Placement = new DraftPlacement("after\"\\€", null),
                DependsOn = [allPrintable, "dep\"\\/\b\f\n\r\t\u0001\u001f€ɸ😀", "plain/AbCdEf0123456789-_"],
                After = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    """{"z":1.0,"2":"two","10":"ten","1":"one","neg":-0.0,"sci":1e20,"esc":"\b\f\n\r\t\"\\/<>&'+ \u0001 € ɸ 😀","obj":{"b":true,"a":null}}""")!,
                Extensions = JsonSerializer.SerializeToElement(new { z = 1, a = "€😀", f = 2.0 }),
                Provenance = [JsonSerializer.SerializeToElement(new { source = "doc", locator = "p.3 \"€\"" })],
            },
            new()
            {
                OperationId = "op-3",
                Kind = "lexical/lexEntry/create",
                EntityId = "ent-3",
                Target = "tgt-3",
                Placement = new DraftPlacement(null, "before-3"),
                DependsOn = ["op-1"],
                After = new Dictionary<string, JsonElement> { ["k"] = JsonSerializer.SerializeToElement(new[] { 3, 1, 2 }) },
                Extensions = JsonSerializer.SerializeToElement("scalar-€\"\\😀"),
                Provenance = [],
            },
            new()
            {
                OperationId = "op-4",
                Kind = "lexical/lexEntry/create",
                Placement = new DraftPlacement(null, null),
                DependsOn = [null!],
                After = null!,
                Extensions = null,
            },
        };

        Assert.Equal(LegacyContentDigest([]), ProposalReview.ContentDigest([]));
        Assert.Equal(LegacyContentDigest([ops[0]]), ProposalReview.ContentDigest([ops[0]]));
        Assert.Equal(LegacyContentDigest(ops), ProposalReview.ContentDigest(ops));
    }

    [Fact]
    public void PureAddProposalWithCreatedTargetsOnly_SkipsSavedProjectRead()
    {
        Directory.CreateDirectory(_root);
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var entryId = CanonicalId.Mint("lexEntry/").Value;
        var senseId = CanonicalId.Mint("lexSense/").Value;
        var create = new DraftOperation
        {
            OperationId = CanonicalId.Mint("operation/").Value,
            Kind = "lexical/lexSense/setGloss",
            EntityId = entryId,
            Target = senseId, // created by the second op below
            After = JsonSerializer.SerializeToElement(new { ws = "en", text = "a" })
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
        var edit = new DraftOperation
        {
            OperationId = CanonicalId.Mint("operation/").Value,
            Kind = "lexical/lexSense/setGloss",
            EntityId = senseId,
            Target = entryId, // created by the first op above
            DependsOn = [create.OperationId],
            After = JsonSerializer.SerializeToElement(new { ws = "en", text = "b" })
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
        var draft = ProposalReviewTests.Draft([create, edit], ProposalReviewTests.Provenance("AuthorLexicalEntry", create, edit));
        var proposalJson = ProposalCommands.BuildProposalJson(draft);
        var intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
        var repository = new ProposalRepository(fixture.Database);
        repository.CreateDraft("pure-add", CanonicalId.Parse(draft.ProposalId),
            JsonSerializer.Serialize(draft, ProposalReviewTests.DraftOptions), TestActors.Person.Identity);
        Assert.Equal(DraftFinalizationResult.Finalized,
            repository.Finalize("pure-add", intentDigest, proposalJson, "Pure add"));
        File.Delete(fixture.Project.FullFwDataPath);

        var outcome = ProposalReview.Read(fixture.Database, fixture.Project, draft.ProposalId, TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(outcome.Value!.SavedProjectNotice);
        Assert.Single(outcome.Value.Entries);
        Assert.Equal(intentDigest, outcome.Value.IntentDigest);

        var countOutcome = ProposalReview.ReadEntryCount(fixture.Database, fixture.Project, draft.ProposalId);
        Assert.True(countOutcome.Succeeded, countOutcome.Refusal?.Message);
        Assert.Equal(1, countOutcome.Value!.EntryCount);
    }

    private static DraftOperation OpWith(string id, string? entityId, string? target, List<string> dependsOn) => new()
    {
        OperationId = id,
        Kind = "k",
        EntityId = entityId,
        Target = target,
        DependsOn = dependsOn,
    };

    private static Dictionary<string, string[]> ReferenceEntryDependencies(
        IReadOnlyList<DraftOperation> operations,
        Dictionary<string, string> ownerOf,
        (string Key, string[] OperationIds)[] entries)
    {
        var edges = OperationDependencyGraph.AllEdges(operations);
        var members = entries.ToDictionary(e => e.Key, e => e.OperationIds.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        return entries.ToDictionary(e => e.Key, e => edges
            .Where(edge => members[e.Key].Contains(edge.DependentOperationId))
            .Select(edge => ownerOf.GetValueOrDefault(edge.RequiredOperationId))
            .OfType<string>().Where(owner => owner != e.Key).Distinct(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);
    }

    private static List<ProposalReview.EntryDraft> ReferenceOrderGrammar(
        List<ProposalReview.EntryDraft> grammar,
        Dictionary<string, string[]> dependsOn,
        Dictionary<string, int> position)
    {
        var ordered = new List<ProposalReview.EntryDraft>();
        var remaining = grammar.OrderBy(entry => entry.OperationIds.Min(operation => position[operation])).ToList();
        while (remaining.Count > 0)
        {
            var ready = remaining.FirstOrDefault(entry => dependsOn[entry.Key]
                .All(required => ordered.Any(done => done.Key == required) ||
                    remaining.All(other => other.Key != required))) ?? remaining[0];
            ordered.Add(ready);
            remaining.Remove(ready);
        }
        return ordered;
    }

    private static string LegacyContentDigest(IReadOnlyList<DraftOperation> operations)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(operations.Select(operation =>
        {
            var placement = operation.Placement is { } p ? new { p.After, p.Before } : null;
            return operation.Provenance.Count == 0
                ? (object)new
                {
                    operation.OperationId, operation.Kind, operation.EntityId, operation.Target, placement,
                    operation.DependsOn, operation.After, operation.Extensions,
                }
                : new
                {
                    operation.OperationId, operation.Kind, operation.EntityId, operation.Target, placement,
                    operation.DependsOn, operation.After, operation.Extensions, operation.Provenance,
                };
        }), options);
        return IntentDigest.Sha256Of(SIL.Motif.Contract.Canonicalization.CanonicalJson.CanonicalizeToUtf8(json));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
