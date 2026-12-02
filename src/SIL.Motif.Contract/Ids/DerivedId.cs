using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Contract.Ids;

/// <summary>An id derived from a role and two strings; the same inputs always give the same id.</summary>
public static class DerivedId
{
    /// <summary>A version-8 style id from <paramref name="role"/> and the two strings.</summary>
    public static CanonicalId Derive(string role, string first, string second)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"motif/{role}\n{first}\n{second}"));
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return CanonicalId.FromGuid(new Guid(bytes));
    }
}
