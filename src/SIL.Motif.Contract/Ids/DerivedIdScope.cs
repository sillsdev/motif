namespace SIL.Motif.Contract.Ids;

/// <summary>
/// While a scope is open on this flow, <see cref="CanonicalId.Mint"/> without a prefix gives ids derived from the scope's key
/// and the order of the calls, so the same compose step gives the same ids on a scratch copy and on the live project.
/// An id the caller says is taken is re-derived with a salt (1, 2, ...), so an id never reuses an existing object.
/// A step runs on one thread; the counter is atomic only so a stray flow cannot corrupt it.
/// </summary>
public static class DerivedIdScope
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Opens a scope; ids minted until it is disposed come from <paramref name="key"/> and a counter.</summary>
    /// <param name="key">What the step is: its verb, input and place.</param>
    /// <param name="isTaken">Says whether a derived id already names an object; such an id is re-derived with a salt.</param>
    public static IDisposable Begin(string key, Func<CanonicalId, bool>? isTaken = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var scope = new Scope(key, Current.Value, isTaken);
        Current.Value = scope;
        return scope;
    }

    internal static bool TryNext(out CanonicalId id)
    {
        id = default;
        if (Current.Value is not { } scope) return false;
        var next = Interlocked.Increment(ref scope.Count) - 1;
        var position = next.ToString(System.Globalization.CultureInfo.InvariantCulture);
        id = DerivedId.Derive("scoped-mint", scope.Key, position);
        for (var salt = 1; scope.IsTaken?.Invoke(id) == true; salt++)
            id = DerivedId.Derive("scoped-mint", scope.Key, position + "#" + salt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }

    private sealed class Scope(string key, Scope? outer, Func<CanonicalId, bool>? isTaken) : IDisposable
    {
        public Func<CanonicalId, bool>? IsTaken { get; } = isTaken;
        public string Key { get; } = key;
        public int Count;
        public void Dispose() => Current.Value = outer;
    }
}
