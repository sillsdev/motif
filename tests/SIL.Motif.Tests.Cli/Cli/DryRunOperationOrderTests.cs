using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Projection;
using SIL.Motif.Tests.TestFixtures;
using DryRunResult = SIL.Motif.Model.DryRun.DryRun;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class DryRunOperationOrderTests
{
    [Fact]
    public void AFreedOperationWaitsForTheRestOfItsLevel()
    {
        var first = Operation(Id(1));
        var second = Operation(Id(2), Id(1));
        var third = Operation(Id(3));

        Assert.Equal([Id(1).Value, Id(3).Value, Id(2).Value], Ordered([first, second, third]));
    }

    [Theory]
    [InlineData("chain")]
    [InlineData("wide")]
    [InlineData("diamonds")]
    [InlineData("random")]
    public void RandomGraphsKeepTheLevelByLevelOrder(string shape)
    {
        for (var seed = 0; seed < 100; seed++)
        {
            var operations = Graph(shape, new Random(seed));

            Assert.Equal(LevelByLevel(operations), Ordered(operations));
        }
    }

    [Fact]
    public void ACycleIsRefused()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            Ordered([Operation(Id(1)), Operation(Id(2), Id(3)), Operation(Id(3), Id(2))]));

        Assert.Contains("cycle", error.Message);
    }

    [Fact]
    public void AnAbsentDependencyIsRefusedBeforeACycle()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            Ordered([Operation(Id(1), Id(2)), Operation(Id(2), Id(1)), Operation(Id(3), Id(4))]));

        Assert.Contains("absent operation", error.Message);
    }

    [Fact]
    public void ALongChainIsOrderedWithoutReadingItsDependenciesAgainAtEachLevel()
    {
        var small = ChainDependencyReads(250);
        var large = ChainDependencyReads(1_000);

        WorkBudget.AssertReadGrowth(small, 250, large, 1_000, "Ordering a Dry Run's operations, reading their dependencies",
            lookAt: "DryRunProjectionBuilder.OrderOperations in src/SIL.Motif.Projection/DryRunProjectionBuilder.cs");
    }

    private static ReadCounter ChainDependencyReads(int length)
    {
        var reads = new ReadCounter();
        var chain = Enumerable.Range(1, length).Select(number => new OperationEnvelope(Id(number), "lexical/lexDb/createEntries",
            dependsOn: new CountedList<OperationDependency>(
                number == 1 ? [] : [new OperationDependency(Id(number - 1))], reads))).ToArray();

        Assert.Equal(chain.Select(operation => operation.OperationId.Value), Ordered(chain));
        return reads;
    }

    private static CanonicalId Id(int number, string prefix = "") =>
        CanonicalId.FromGuid(new Guid(number, 0, 0, new byte[8]), prefix);

    private static OperationEnvelope Operation(CanonicalId id, params CanonicalId[] dependsOn) =>
        new(id, "lexical/lexDb/createEntries",
            dependsOn: dependsOn.Select(dependency => new OperationDependency(dependency)).ToArray());

    // Edges point from a later to an earlier node of a hidden order, and the authored order is shuffled.
    private static OperationEnvelope[] Graph(string shape, Random random)
    {
        var count = random.Next(1, 60);
        var operations = new OperationEnvelope[count];
        for (var node = 0; node < count; node++)
        {
            var dependsOn = new List<int>();
            if (node > 0)
                switch (shape)
                {
                    case "chain":
                        dependsOn.Add(node - 1);
                        break;
                    case "wide":
                        if (random.Next(3) == 0) dependsOn.Add(random.Next(Math.Min(node, 3)));
                        break;
                    case "diamonds":
                        dependsOn.Add(node % 3 == 0 ? node - 1 : node - node % 3);
                        if (node % 3 == 0) dependsOn.Add(node - 2);
                        break;
                    default:
                        for (var edge = random.Next(5); edge > 0; edge--) dependsOn.Add(random.Next(node));
                        break;
                }
            if (dependsOn.Count > 0 && random.Next(4) == 0) dependsOn.Add(dependsOn[0]);
            operations[node] = Operation(Id(node + 1),
                dependsOn.Select(prior => Id(prior + 1, random.Next(5) == 0 ? "other" : "")).ToArray());
        }
        random.Shuffle(operations);
        return operations;
    }

    private static string[] Ordered(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string>(), Id(1000), null, operations);
        var dryRun = new DryRunResult("intent/one", "Baseline", [], "effects/one",
            new BoundDryRunAnchor("intent/one", "footprint/one", "effects/one", "runner", "lcm",
                "projection", "2026-01-01T00:00:00Z"));
        return DryRunProjectionBuilder.Build("proposal/one", dryRun, proposal).Operations!
            .Select(view => view.OperationId).ToArray();
    }

    // The reference: repeatedly take every operation with nothing left to wait for, in authored order.
    private static string[] LevelByLevel(IReadOnlyList<OperationEnvelope> operations)
    {
        var remaining = operations.Select(operation => operation.OperationId).ToHashSet();
        var emitted = new List<string>(operations.Count);
        while (remaining.Count > 0)
        {
            var ready = operations.Where(operation => remaining.Contains(operation.OperationId) &&
                operation.DependsOn.All(dependency => !remaining.Contains(dependency.OperationId))).ToArray();
            Assert.NotEmpty(ready);
            foreach (var operation in ready)
            {
                remaining.Remove(operation.OperationId);
                emitted.Add(operation.OperationId.Value);
            }
        }
        return emitted.ToArray();
    }
}
