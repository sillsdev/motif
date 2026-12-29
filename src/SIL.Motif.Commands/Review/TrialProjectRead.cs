using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.HandAnalysis;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The project reads that the parts of one Trial read share: one load of the Baseline, and what people and the assistant
/// have said about the words, read once. Outside such a scope every read opens and closes a copy of its own.
/// </summary>
internal sealed class TrialProjectRead : IDisposable
{
    private static readonly AsyncLocal<TrialProjectRead?> CurrentRead = new();
    private readonly TrialProjectRead? _outer;
    private readonly BaselineReadScope _baseline;

    private TrialProjectRead()
    {
        _outer = CurrentRead.Value;
        _baseline = BaselineReadScope.Begin();
        CurrentRead.Value = _outer ?? this;
    }

    internal static TrialProjectRead? Current => CurrentRead.Value;

    /// <summary>The opinions the project held when this read first asked for them.</summary>
    internal AnalysisOpinionSet? Opinions { get; set; }

    internal static TrialProjectRead Begin() => new();

    /// <summary>The Baseline at <paramref name="fwDataPath"/>, through the shared load when a scope is open.</summary>
    internal static BaselineReadLease OpenBaseline(string fwDataPath) => Current is null
        ? new BaselineReadLease(BaselineReadCache.Open(fwDataPath), owned: true)
        : BaselineReadScope.Open(fwDataPath);

    public void Dispose()
    {
        _baseline.Dispose();
        CurrentRead.Value = _outer;
    }
}
