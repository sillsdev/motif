using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Ids derived from what an intent says, so composing it on a scratch copy and on the live project gives the same operations.
/// </summary>
public static class DerivedIdentity
{
    /// <summary>A version-8 style id from the role and two strings; the same inputs always give the same id.</summary>
    public static CanonicalId Derive(string role, string first, string second)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"motif/{role}\n{first}\n{second}"));
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return CanonicalId.FromGuid(new Guid(bytes));
    }
}
