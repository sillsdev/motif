using System.Runtime.ExceptionServices;
using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace SIL.Motif.Tests.TestInfrastructure;

public sealed class ShardedTestFrameworkTests
{
    [Fact]
    public void ShardsPartitionEveryClassExactlyOnce()
    {
        var classes = Enumerable.Range(0, 500).Select(i => $"SIL.Motif.Tests.Sample{i}Tests").ToArray();

        foreach (var count in new[] { 1, 2, 3, 4, 7 })
        {
            var shards = classes.GroupBy(name => ShardedTestFramework.ShardOf(name, count)).ToArray();
            Assert.All(shards, shard => Assert.InRange(shard.Key, 0, count - 1));
            Assert.Equal(classes.Length, shards.Sum(shard => shard.Count()));
            Assert.Equal(count, shards.Length);
        }
    }

    [Fact]
    public void AClassBelongsToTheSameShardInEveryProcess()
    {
        // A fixed expectation, not a recomputation: a per-process hash would pass a same-process comparison.
        Assert.Equal(3, ShardedTestFramework.ShardOf("SIL.Motif.Tests.Cli.PendingApplyArgvTests", 4));
        Assert.Equal(0, ShardedTestFramework.ShardOf("SIL.Motif.Tests.Cli.PendingApplyArgvTests", 1));
    }

    [Fact]
    public void WeightsDealTheHeaviestClassesApart()
    {
        var weights = new Dictionary<string, double> { ["A"] = 100, ["B"] = 90, ["C"] = 20, ["D"] = 10 };

        var assignment = ShardedTestFramework.Assign(["D", "C", "B", "A", "E"], 2, weights);

        Assert.NotEqual(assignment["A"], assignment["B"]);
        Assert.Equal(assignment["B"], assignment["C"]);
        Assert.Equal(assignment["A"], assignment["D"]);
        Assert.Equal(assignment["A"], assignment["E"]);
        Assert.Equal(assignment, ShardedTestFramework.Assign(["E", "A", "B", "C", "D"], 2, weights));
    }

    [Fact]
    public void CacheCollectionsAreBalancedByRecordedSeconds()
    {
        var weights = new Dictionary<string, double>();
        var (heavy, otherHeavy, small, elsewhere) = (typeof(int), typeof(long), typeof(byte), typeof(char));
        weights[heavy.FullName!] = 100;
        weights[otherHeavy.FullName!] = 90;
        Assert.All(
            [LcmCacheParallelCollections.Group0, LcmCacheParallelCollections.Group1,
                LcmCacheParallelCollections.Group2, LcmCacheParallelCollections.Group3],
            name => Assert.StartsWith(ShardedTestFramework.InterchangeableCollectionPrefix, name, StringComparison.Ordinal));
        IXunitTestCase[] cases =
        [
            .. Cases(LcmCacheParallelCollections.Group0, heavy, otherHeavy),
            .. Cases(LcmCacheParallelCollections.Group1, small),
            .. Cases("Other", elsewhere),
        ];

        ShardedTestFramework.BalanceCacheCollections(cases, weights);

        string[] ClassesIn(string name) => cases
            .Where(testCase => testCase.TestMethod.TestClass.TestCollection.DisplayName == name)
            .Select(testCase => testCase.TestMethod.TestClass.Class.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([heavy.FullName!], ClassesIn(LcmCacheParallelCollections.Group0));
        Assert.Equal(new[] { otherHeavy.FullName!, small.FullName! }.Order(StringComparer.Ordinal),
            ClassesIn(LcmCacheParallelCollections.Group1));
        Assert.Equal([elsewhere.FullName!], ClassesIn("Other"));
    }

    [Fact]
    public void CollectionsStartHeaviestFirst()
    {
        var weights = new Dictionary<string, double>
        {
            [typeof(int).FullName!] = 5,
            [typeof(long).FullName!] = 3,
            [typeof(byte).FullName!] = 4,
        };

        IXunitTestCase[] cases =
        [
            .. Cases("a unknown", typeof(char)),
            .. Cases("b one class", typeof(int)),
            .. Cases("c two classes", typeof(long), typeof(byte)),
            .. Cases("A unknown", typeof(short)),
        ];

        var ordered = ShardedTestFramework.HeaviestFirst(
            cases.Select(testCase => testCase.TestMethod.TestClass.TestCollection).Distinct(), cases, weights);

        Assert.Equal(["c two classes", "b one class", "A unknown", "a unknown"],
            ordered.Select(collection => collection.DisplayName));
    }

    private static IEnumerable<IXunitTestCase> Cases(string collectionName, params Type[] types)
    {
        var assembly = new TestAssembly(Reflector.Wrap(typeof(ShardedTestFrameworkTests).Assembly));
        var collection = new TestCollection(assembly, null, collectionName);
        return types.Select(type => (IXunitTestCase)new ShardedTestFrameworkLeakTests.ProbeTestCase(
            new Xunit.Sdk.NullMessageSink(),
            new TestMethod(new TestClass(collection, Reflector.Wrap(type)),
                Reflector.Wrap(typeof(object).GetMethod(nameof(ToString))!)),
            [])).ToList();
    }

    [Fact]
    public void WithoutWeightsAClassKeepsItsHashedShard() =>
        Assert.Equal(ShardedTestFramework.ShardOf("SIL.Motif.Tests.Cli.PendingApplyArgvTests", 4),
            ShardedTestFramework.Assign(["SIL.Motif.Tests.Cli.PendingApplyArgvTests"], 4, null)
                ["SIL.Motif.Tests.Cli.PendingApplyArgvTests"]);

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", null, null)]
    [InlineData("0/1", 0, 1)]
    [InlineData("3/4", 3, 4)]
    public void AShardValueParsesAsIndexOverCount(string? value, int? index, int? count)
    {
        var shard = ShardedTestFramework.ParseShard(value);
        Assert.Equal(index, shard?.Index);
        Assert.Equal(count, shard?.Count);
    }

    [Theory]
    [InlineData("4/4")]
    [InlineData("-1/4")]
    [InlineData("1/0")]
    [InlineData("1")]
    [InlineData("a/b")]
    public void AMalformedShardValueIsRefusedRatherThanRunningNothing(string value) =>
        Assert.Throws<InvalidOperationException>(() => ShardedTestFramework.ParseShard(value));

    [Fact]
    public void AClassSelectionKeepsNamedClassesAndPrefixedNestedOnes()
    {
        var selection = new TestClassSelection(["# a comment", "A.B.Kept", "", "A.C.Outer+*"]);

        Assert.True(selection.Includes("A.B.Kept"));
        Assert.True(selection.Includes("A.C.Outer+Inner"));
        Assert.False(selection.Includes("A.B.KeptToo"));
        Assert.False(selection.Includes("A.C.Outer"));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ShardedTestFrameworkLeakCollection
{
    public const string Name = "ShardedTestFrameworkLeak";
}

[Collection(ShardedTestFrameworkLeakCollection.Name)]
public sealed class ShardedTestFrameworkLeakTests
{
    private static readonly string[] IsolatedVariables =
    [
        ShardedTestFramework.ShardVariable,
        ShardedTestFramework.WeightsVariable,
        TestFailureLog.PathVariable,
        TestClassSelection.Variable,
        "MOTIF_TEST_LEVELS",
    ];

    [Fact]
    public void AnAsyncTestHoldingATempDirectoryAcrossAnAwaitDoesNotReportALeak()
    {
        using var gate = new AsyncProbeGate();
        var sawFinishedBeforeRelease = false;
        var sawCleanupFailureBeforeRelease = false;

        var outcome = RunProbe(
            typeof(AsyncTempProbe),
            nameof(AsyncTempProbe.HoldsTempDirectoryAcrossAwait),
            gate,
            afterStart: (sink, startFailed) =>
            {
                if (!startFailed)
                {
                    Wait.Until(() => gate.Entered.IsSet || sink.Finished,
                        "async probe to suspend or finish",
                        detail: () => string.Join(" | ", sink.Events));
                    sawFinishedBeforeRelease = sink.Finished;
                    sawCleanupFailureBeforeRelease = sink.CleanupFailures.Count > 0;
                }
                gate.Release.TrySetResult();
            });

        Assert.True(outcome.Passed == 1 && outcome.Failed == 0,
            $"Expected 1 passed / 0 failed, got {outcome.Passed}/{outcome.Failed}: {string.Join(" | ", outcome.Events)}");
        Assert.False(sawFinishedBeforeRelease);
        Assert.False(sawCleanupFailureBeforeRelease);
        Assert.Empty(outcome.CleanupFailures);
        Assert.True(gate.Disposed);
        Assert.NotNull(gate.CreatedPath);
        Assert.False(Directory.Exists(gate.CreatedPath));
    }

    [Fact]
    public void AnUndisposedTempDirectoryEmitsAssemblyCleanupFailureBeforeFinished()
    {
        var gate = new LeakProbeGate();
        RunOutcome outcome;
        string leakedPath;
        try
        {
            outcome = RunProbe(
                typeof(LeakingTempProbe),
                nameof(LeakingTempProbe.LeavesTempDirectoryUndisposed),
                gate);
            Assert.True(gate.Leaked is not null,
                $"Probe did not record a leaked directory: {string.Join(" | ", outcome.Events)}");
            leakedPath = gate.Leaked!.FullName;
        }
        finally
        {
            gate.Leaked?.Dispose();
        }

        Assert.Equal(1, outcome.Passed);
        Assert.Equal(0, outcome.Failed);
        var failure = Assert.Single(outcome.CleanupFailures);
        var message = string.Join('\n', failure.Messages);
        Assert.Contains("The test run left temporary directories behind; dispose each TestTempDirectory:", message, StringComparison.Ordinal);
        Assert.Contains(leakedPath, message, StringComparison.Ordinal);
        Assert.True(outcome.SawCleanupFailureBeforeFinished);
    }

    [Fact]
    public void AWeightedRunBalancesTheCacheCollectionsAndStartsTheHeaviestFirst()
    {
        using var folder = TestTempDirectory.Create("source-approval-");
        var weights = Path.Combine(folder.FullName, "weights.json");
        File.WriteAllText(weights, JsonSerializer.Serialize(new Dictionary<string, double>
        {
            [typeof(LightProbe).FullName!] = 1,
            [typeof(HeavyProbe).FullName!] = 5,
            [typeof(MiddleProbe).FullName!] = 2,
        }));
        var scopes = IsolatedVariables.Select(name => TestProcessEnvironment.Set(
            name, name == ShardedTestFramework.WeightsVariable ? weights : null)).ToArray();
        var savedDirectory = Environment.CurrentDirectory;
        try
        {
            using var finished = new ManualResetEventSlim();
            var sink = new RecordingSink(finished);
            var assembly = typeof(ShardedTestFrameworkLeakTests).Assembly;
            var testAssembly = new TestAssembly(Reflector.Wrap(assembly));
            var first = new TestCollection(testAssembly, null, LcmCacheParallelCollections.Group0);
            var second = new TestCollection(testAssembly, null, LcmCacheParallelCollections.Group1);
            IXunitTestCase Case(ITestCollection collection, Type type) => new ProbeTestCase(sink, new TestMethod(
                new TestClass(collection, Reflector.Wrap(type)), Reflector.Wrap(type.GetMethod("Run")!)), []);

            using var framework = new ShardedTestFramework(sink);
            using var executor = framework.GetExecutor(assembly.GetName());
            var options = new ExecutionOptions();
            options.SetValue("xunit.execution.DisableParallelization", true);
            options.SetValue("xunit.execution.SynchronousMessageReporting", true);
            executor.RunTests(
                [Case(first, typeof(LightProbe)), Case(first, typeof(HeavyProbe)), Case(second, typeof(MiddleProbe))],
                sink, options);
            Wait.Bound(finished, "sharded framework executor to emit ITestAssemblyFinished");

            var started = sink.Events.Where(line => line.StartsWith("Started: ", StringComparison.Ordinal)).ToArray();
            Assert.Equal(3, started.Length);
            Assert.Equal($"Started: {first.DisplayName} {nameof(HeavyProbe)}", started[0]);
            Assert.Equal(
                new[] { $"Started: {second.DisplayName} {nameof(LightProbe)}", $"Started: {second.DisplayName} {nameof(MiddleProbe)}" },
                started[1..].Order(StringComparer.Ordinal));
        }
        finally
        {
            Environment.CurrentDirectory = savedDirectory;
            for (var index = scopes.Length - 1; index >= 0; index--) scopes[index].Dispose();
        }
    }

    private static RunOutcome RunProbe(
        Type probeType, string methodName, object argument, Action<RecordingSink, bool>? afterStart = null)
    {
        var scopes = IsolatedVariables.Select(name => TestProcessEnvironment.Set(name, null)).ToArray();
        var savedDirectory = Environment.CurrentDirectory;
        try
        {

            using var finished = new ManualResetEventSlim();
            var sink = new RecordingSink(finished);
            var assembly = typeof(ShardedTestFrameworkLeakTests).Assembly;
            var testAssembly = new TestAssembly(Reflector.Wrap(assembly));
            var collection = new TestCollection(testAssembly, collectionDefinition: null, displayName: "probe");
            var testClass = new TestClass(collection, Reflector.Wrap(probeType));
            var method = new TestMethod(testClass, Reflector.Wrap(probeType.GetMethod(methodName)!));
            var testCase = new ProbeTestCase(sink, method, [argument]);

            using var framework = new ShardedTestFramework(sink);
            using var executor = framework.GetExecutor(assembly.GetName());
            var options = new ExecutionOptions();
            options.SetValue("xunit.execution.DisableParallelization", true);
            options.SetValue("xunit.execution.SynchronousMessageReporting", true);

            Exception? startException = null;
            try
            {
                executor.RunTests([testCase], sink, options);
            }
            catch (Exception exception)
            {
                startException = exception;
            }

            afterStart?.Invoke(sink, startException is not null);
            if (sink.Started) Wait.Bound(finished, "sharded framework executor to emit ITestAssemblyFinished");
            if (startException is not null) ExceptionDispatchInfo.Capture(startException).Throw();
            Wait.Bound(finished, "sharded framework executor to emit ITestAssemblyFinished");
            return sink.ToOutcome();
        }
        finally
        {
            Environment.CurrentDirectory = savedDirectory;
            for (var index = scopes.Length - 1; index >= 0; index--) scopes[index].Dispose();
        }
    }

    internal sealed class ProbeTestCase : XunitTestCase
    {
        [Obsolete("Required by IXunitSerializable.", error: false)]
        public ProbeTestCase() { }

        public ProbeTestCase(IMessageSink diagnosticMessageSink, ITestMethod testMethod, object[] testMethodArguments)
            : base(diagnosticMessageSink, TestMethodDisplay.ClassAndMethod, TestMethodDisplayOptions.None,
                testMethod, testMethodArguments)
        {
        }

        protected override void Initialize()
        {
            Method = TestMethod.Method;
            DisplayName = BaseDisplayName;
            Traits = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class ExecutionOptions : ITestFrameworkExecutionOptions
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public TValue GetValue<TValue>(string name) =>
            _values.TryGetValue(name, out var value) && value is TValue typed ? typed : default!;

        public void SetValue<TValue>(string name, TValue value) => _values[name] = value;
    }

    private sealed record RunOutcome(
        int Passed, int Failed, IReadOnlyList<ITestAssemblyCleanupFailure> CleanupFailures,
        bool SawCleanupFailureBeforeFinished, IReadOnlyList<string> Events);

    private sealed class RecordingSink(ManualResetEventSlim finished) : LongLivedMarshalByRefObject, IMessageSink
    {
        private readonly object _gate = new();
        private readonly List<ITestAssemblyCleanupFailure> _cleanupFailures = [];
        private readonly List<string> _events = [];
        private int _passed;
        private int _failed;
        private bool _started;
        private bool _sawCleanupFailureBeforeFinished;

        public bool Started { get { lock (_gate) return _started; } }
        public bool Finished => finished.IsSet;
        public IReadOnlyList<string> Events { get { lock (_gate) return _events.ToArray(); } }

        public IReadOnlyList<ITestAssemblyCleanupFailure> CleanupFailures
        {
            get { lock (_gate) return _cleanupFailures.ToArray(); }
        }

        public bool OnMessage(IMessageSinkMessage message)
        {
            lock (_gate)
            {
                _events.Add(message switch
                {
                    IFailureInformation failure => $"{message.GetType().Name}: {string.Join("; ", failure.Messages)}",
                    IDiagnosticMessage diagnostic => $"Diagnostic: {diagnostic.Message}",
                    ITestSkipped skipped => $"Skipped: {skipped.Reason}",
                    ITestStarting starting => $"Started: {starting.TestCollection.DisplayName} " +
                                              starting.TestClass.Class.Name.Split('+')[^1],
                    _ => message.GetType().Name,
                });
                switch (message)
                {
                    case ITestAssemblyStarting:
                        _started = true;
                        break;
                    case ITestPassed:
                        _passed++;
                        break;
                    case ITestFailed:
                        _failed++;
                        break;
                    case ITestAssemblyCleanupFailure failure:
                        _cleanupFailures.Add(failure);
                        if (!finished.IsSet) _sawCleanupFailureBeforeFinished = true;
                        break;
                    case ITestAssemblyFinished:
                        finished.Set();
                        break;
                }
            }
            return true;
        }

        public RunOutcome ToOutcome()
        {
            lock (_gate)
                return new RunOutcome(_passed, _failed, _cleanupFailures.ToArray(),
                    _sawCleanupFailureBeforeFinished, _events.ToArray());
        }
    }

    private sealed class AsyncProbeGate : IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? CreatedPath { get; set; }
        public bool Disposed { get; set; }
        public void Dispose() => Entered.Dispose();
    }

    private sealed class AsyncTempProbe : IDisposable
    {
        private TestTempDirectory? _temp;
        private AsyncProbeGate? _gate;

        public async Task HoldsTempDirectoryAcrossAwait(AsyncProbeGate gate)
        {
            _gate = gate;
            _temp = TestTempDirectory.Create("source-approval-");
            gate.CreatedPath = _temp.FullName;
            gate.Entered.Set();
            await gate.Release.Task;
        }

        public void Dispose()
        {
            _temp?.Dispose();
            if (_gate is not null) _gate.Disposed = true;
        }
    }

    private sealed class LightProbe
    {
        public void Run() { }
    }

    private sealed class HeavyProbe
    {
        public void Run() { }
    }

    private sealed class MiddleProbe
    {
        public void Run() { }
    }

    private sealed class LeakProbeGate
    {
        public TestTempDirectory? Leaked { get; set; }
    }

    private sealed class LeakingTempProbe
    {
        public void LeavesTempDirectoryUndisposed(LeakProbeGate gate) =>
            gate.Leaked = TestTempDirectory.Create("source-approval-");
    }
}
