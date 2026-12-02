using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Contract.Ids;

/// <summary>
/// While a scope is open on this flow, <see cref="CanonicalId.Mint"/> without a prefix gives ids derived from the scope's key
/// and the order of the calls, so the same compose step gives the same ids on a scratch copy and on the live project.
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
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"motif/scoped-mint\n{scope.Key}\n{scope.Next++}"));
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        id = CanonicalId.FromGuid(new Guid(bytes));
        return true;
    }

    private sealed class Scope(string key, Scope? outer) : IDisposable
    {
        public string Key { get; } = key;
        public int Next;
        public void Dispose() => Current.Value = outer;
    }
}
