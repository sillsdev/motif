using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Contract.Canonicalization;

/// <summary>
/// Computes the Proposal intent digest: RFC 8785 canonical JSON bytes over the intent
/// projection, then SHA-256, rendered as <c>sha256:</c> + 64 lowercase hex characters — the Change
/// Set contract's "Canonical JSON and hashes" rule.
/// </summary>
public static class IntentDigest
{
    /// <summary>Versioned identifier of the canonical Proposal intent projection and its hash algorithm.</summary>
    public const string Algorithm = "motif-intent-v1/rfc8785/sha256";

    /// <summary>The RFC 8785 canonical UTF-8 bytes of the Proposal's intent projection.</summary>
    public static byte[] CanonicalBytes(Proposal proposal)
    {
        using var stream = new MemoryStream();
        IntentProjectionWriter.WriteCanonicalTo(proposal, stream);
        return stream.ToArray();
    }

    // Only the parser's Proposals are remembered: their lists are never changed afterwards.
    private static readonly ConditionalWeakTable<Proposal, StrongBox<string?>> Parsed = new();

    /// <summary>Documents this thread has hashed, for work tests.</summary>
    [ThreadStatic] internal static int HashedForTest;

    internal static void Remember(Proposal proposal) => Parsed.GetValue(proposal, _ => new StrongBox<string?>());

    /// <summary>The intent digest, as <c>sha256:</c> followed by 64 lowercase hex characters.</summary>
    public static string Compute(Proposal proposal) =>
        Parsed.TryGetValue(proposal, out var digest) ? digest.Value ??= Hash(proposal) : Hash(proposal);

    private static string Hash(Proposal proposal)
    {
        HashedForTest++;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new IncrementalHashStream(hasher);
        IntentProjectionWriter.WriteCanonicalTo(proposal, stream);
        return "sha256:" + ToLowerHex(hasher.GetHashAndReset());
    }

    /// <summary>Hashes already-canonicalized UTF-8 bytes and renders as <c>sha256:&lt;hex&gt;</c>.</summary>
    public static string Sha256Of(byte[] canonicalUtf8Bytes)
    {
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(canonicalUtf8Bytes);
        return "sha256:" + ToLowerHex(hash);
    }

    private sealed class IncrementalHashStream(IncrementalHash hasher) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => hasher.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => hasher.AppendData(buffer);
    }

    private static string ToLowerHex(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
            builder.Append(b.ToString("x2"));
        return builder.ToString();
    }
}
