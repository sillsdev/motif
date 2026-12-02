namespace SIL.Motif.Contract.Ids;

/// <summary>
/// While a scope is open on this flow, <see cref="CanonicalId.Mint"/> without a prefix gives ids derived from the scope's key
/// and the order of the calls, so the same compose step gives the same ids on a scratch copy and on the live project.
/// A step runs on one thread; the counter is atomic only so a stray flow cannot corrupt it.
/// </summary>
public static class DerivedIdScope
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Opens a scope; ids minted until it is disposed come from <paramref name="key"/> and a counter.</summary>
    public static IDisposable Begin(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var scope = new Scope(key, Current.Value);
        Current.Value = scope;
        return scope;
    }

    internal static bool TryNext(out CanonicalId id)
    {
        id = default;
        if (Current.Value is not { } scope) return false;
        var next = Interlocked.Increment(ref scope.Count) - 1;
        id = DerivedId.Derive("scoped-mint", scope.Key, next.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }

    private sealed class Scope(string key, Scope? outer) : IDisposable
    {
        public string Key { get; } = key;
        public int Count;
        public void Dispose() => Current.Value = outer;
    }
}
