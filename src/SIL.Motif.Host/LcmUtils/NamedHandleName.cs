using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>Short fixed-length mutex names: a prefix plus 16 hex digits of the SHA-256 of a path or other text.</summary>
/// <remarks>On macOS a named mutex name over 31 characters throws ArgumentException.</remarks>
public static class NamedHandleName
{
    public const int MaxLength = 31;
    private const int DigestLength = 16;

    /// <summary>The same prefix and key give the same name; the prefix must leave room for the digest and any marker suffix.</summary>
    public static string Create(string prefix, string key)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..DigestLength];
        return prefix + digest;
    }
}
