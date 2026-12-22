using System.Security.Cryptography;
using System.Text.Json;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The identity of the grammar a parser reads, taken from the snapshot PanGloss imports from a project rather than from the project's
/// bytes, so the texts, their segments and every other part of the project the parser never reads cannot change it.
/// </summary>
/// <remarks>
/// Two parts of the snapshot are left out because PanGloss's own grammar hash leaves out the first and nothing in a parse reads the second:
/// <c>conversionProvenance</c> (import diagnostics: what the importer saw, not what it kept) and <c>project.name</c> (the file name
/// of the project, which only labels the compiled grammar). Everything else is hashed as written, in order, so a changed allomorph, rule,
/// feature or guid changes the identity.
/// </remarks>
internal static class GrammarContentDigest
{
    /// <summary>The snapshot's top-level section that records how the import went and is not part of the grammar.</summary>
    internal const string ProvenanceSection = "conversionProvenance";

    /// <summary>The version of the rule below; raise it with any change to the digest, so digests remembered under the old rule are not used.</summary>
    internal const int RuleVersion = 1;

    /// <summary>The digest of a <c>pangloss.snapshot</c> JSON document, as lowercase hex.</summary>
    public static string OfSnapshot(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetString() != SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.SnapshotSchemaId)
            throw new RealizesIndexException("pangloss import wrote no grammar snapshot, so the parse index cannot be keyed on the grammar.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var sink = new HashingStream(hash))
        using (var writer = new Utf8JsonWriter(sink))
        {
            writer.WriteStartObject();
            foreach (var section in root.EnumerateObject())
            {
                if (section.Name == ProvenanceSection) continue;
                writer.WritePropertyName(section.Name);
                if (section is { Name: "project", Value.ValueKind: JsonValueKind.Object })
                {
                    writer.WriteStartObject();
                    foreach (var field in section.Value.EnumerateObject().Where(field => field.Name != "name")) field.WriteTo(writer);
                    writer.WriteEndObject();
                }
                else section.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private sealed class HashingStream(IncrementalHash hash) : Stream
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
        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
    }
}
