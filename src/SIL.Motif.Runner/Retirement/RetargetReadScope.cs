using SIL.LCModel;

namespace SIL.Motif.Runner.Retirement;

/// <summary>
/// Keeps the whole-project scans a retarget's footprint needs for as long as one read of the project lasts, during
/// which nothing writes. Without an open scope every read scans.
/// </summary>
internal sealed class RetargetReadScope : IDisposable
{
    [ThreadStatic] private static RetargetReadScope? _current;
    private readonly RetargetReadScope? _outer;
    private readonly Dictionary<string, string> _censuses = new(StringComparer.Ordinal);
    private Dictionary<Guid, List<ISegment>>? _textUses;

    private RetargetReadScope() => _outer = _current;

    /// <summary>Told "census" or "text-uses" each time the whole project is scanned.</summary>
    internal static AsyncLocal<Action<string>?> ScannedForTest { get; } = new();

    internal static RetargetReadScope? Current => _current;

    internal static RetargetReadScope Open() => _current = new RetargetReadScope();

    internal string Census(IReadOnlyList<Guid> forms, Func<string> compute)
    {
        var key = string.Join(' ', forms.Distinct().Order());
        if (!_censuses.TryGetValue(key, out var digest)) _censuses.Add(key, digest = compute());
        return digest;
    }

    internal IReadOnlyList<ISegment> TextUses(Guid wordform, Func<Dictionary<Guid, List<ISegment>>> index) =>
        (_textUses ??= index()).TryGetValue(wordform, out var segments) ? segments : [];

    public void Dispose() => _current = _outer;
}
