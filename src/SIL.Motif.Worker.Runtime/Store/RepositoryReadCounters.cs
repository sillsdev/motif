namespace SIL.Motif.Worker.Store;

internal readonly record struct RepositoryReadCount(long Queries, long RecordsDeserialized,
    long BaselineJsonPayloadBytes = 0, long BaselineOccurrenceTuples = 0,
    long ProposalDocuments = 0, long MostProposalDocumentsAtOnce = 0, long JobPayloads = 0)
{
    public RepositoryReadCount Since(RepositoryReadCount earlier) =>
        new(Queries - earlier.Queries, RecordsDeserialized - earlier.RecordsDeserialized,
            BaselineJsonPayloadBytes - earlier.BaselineJsonPayloadBytes,
            BaselineOccurrenceTuples - earlier.BaselineOccurrenceTuples,
            ProposalDocuments - earlier.ProposalDocuments, MostProposalDocumentsAtOnce,
            JobPayloads - earlier.JobPayloads);
}

internal static class RepositoryReadCounters
{
    private static readonly AsyncLocal<RepositoryReadScope?> Current = new();

    public static RepositoryReadScope BeginScope()
    {
        var scope = new RepositoryReadScope(Current.Value);
        Current.Value = scope;
        return scope;
    }

    public static void QueryExecuted()
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Previous)
            scope.QueryExecuted();
    }

    /// <summary>One query gave this many Proposals with their documents, all held together.</summary>
    public static void ProposalDocumentsRead(int count)
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Previous)
            scope.ProposalDocumentsRead(count);
    }

    /// <summary>One job was read with its input and result.</summary>
    public static void JobPayloadRead()
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Previous)
            scope.JobPayloadRead();
    }

    public static void RecordDeserialized(long baselineJsonPayloadBytes = 0, long baselineOccurrenceTuples = 0)
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Previous)
            scope.RecordDeserialized(baselineJsonPayloadBytes, baselineOccurrenceTuples);
    }

    internal sealed class RepositoryReadScope : IDisposable
    {
        internal RepositoryReadScope? Previous { get; }
        private long _queries;
        private long _recordsDeserialized;
        private long _baselineJsonPayloadBytes;
        private long _baselineOccurrenceTuples;
        private long _proposalDocuments;
        private long _mostProposalDocumentsAtOnce;
        private long _jobPayloads;
        private int _disposed;

        public RepositoryReadScope(RepositoryReadScope? previous) => Previous = previous;

        public RepositoryReadCount Snapshot() =>
            new(Interlocked.Read(ref _queries), Interlocked.Read(ref _recordsDeserialized),
                Interlocked.Read(ref _baselineJsonPayloadBytes), Interlocked.Read(ref _baselineOccurrenceTuples),
                Interlocked.Read(ref _proposalDocuments), Interlocked.Read(ref _mostProposalDocumentsAtOnce),
                Interlocked.Read(ref _jobPayloads));

        public void QueryExecuted()
        {
            if (Volatile.Read(ref _disposed) == 0) Interlocked.Increment(ref _queries);
        }

        // One flow reads at a time, so the largest needs no compare-and-swap.
        public void ProposalDocumentsRead(int count)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Interlocked.Add(ref _proposalDocuments, count);
            if (count > Interlocked.Read(ref _mostProposalDocumentsAtOnce))
                Interlocked.Exchange(ref _mostProposalDocumentsAtOnce, count);
        }

        public void JobPayloadRead()
        {
            if (Volatile.Read(ref _disposed) == 0) Interlocked.Increment(ref _jobPayloads);
        }

        public void RecordDeserialized(long baselineJsonPayloadBytes, long baselineOccurrenceTuples)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Interlocked.Increment(ref _recordsDeserialized);
            Interlocked.Add(ref _baselineJsonPayloadBytes, baselineJsonPayloadBytes);
            Interlocked.Add(ref _baselineOccurrenceTuples, baselineOccurrenceTuples);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            if (ReferenceEquals(Current.Value, this)) Current.Value = Previous;
        }
    }
}
