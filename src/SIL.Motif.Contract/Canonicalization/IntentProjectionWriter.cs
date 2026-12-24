using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Contract.Canonicalization;

/// <summary>
/// Renders a <see cref="Proposal"/>'s intent projection as (pre-canonicalization) JSON
/// text: exactly the fields the Change Set contract's "Canonical JSON and hashes" section
/// includes in the digest — contract group versions, the declared prerequisite (if any),
/// operation order, operation IDs, kinds, targets and new entity IDs, desired values, dependencies,
/// and explicit storage-GUID overrides. Unordered collections are presorted by byte-ordinal
/// comparison of the UTF-8 encoding of the canonical identity string (ADR 0012 decision 10). The
/// output still needs RFC 8785
/// canonicalization (member-name sort order, ES6 number formatting, escaping) — that is
/// <see cref="IntentDigest"/>'s job via the JCS reference implementation.
/// </summary>
/// <remarks>
/// The operations of an Answer (see <see cref="AnswerOperations"/>) are never written, so the digest covers the
/// Proposal's grammar operations only.
/// Excluded fields are simply never written: <c>proposalId</c>, <c>rationale</c>,
/// <c>confidence</c>, <c>provenance</c>, and every <c>extensions</c> object. An absent optional
/// field is omitted entirely rather than written as JSON <c>null</c>, consistent with "omission
/// always means leave untouched" — the projection must not manufacture a distinction the Change
/// Set did not author.
/// </remarks>
public static class IntentProjectionWriter
{
    public static string WriteProjectionJson(Proposal proposal)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();

            writer.WriteStartObject("contractVersions");
            foreach (var entry in AnswerOperations.VersionsWithoutAnswers(proposal))
                writer.WriteString(entry.Key, entry.Value);
            writer.WriteEndObject();

            if (proposal.Requires.Count > 0)
            {
                writer.WriteStartArray("requires");
                foreach (var id in proposal.Requires.OrderBy(x => x, CanonicalId.SpellingOrder))
                    writer.WriteStringValue(id.Value);
                writer.WriteEndArray();
            }

            writer.WriteStartArray("operations");
            foreach (var operation in proposal.Operations.Where(operation => !AnswerOperations.IsAnswer(operation)))
                WriteOperation(writer, operation);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Streams the RFC 8785 canonical UTF-8 bytes of <paramref name="proposal"/>'s intent projection directly
    /// to <paramref name="output"/>, avoiding full-document JCS DOM construction over large <c>dependsOn</c> arrays.
    /// </summary>
    internal static void WriteCanonicalTo(Proposal proposal, Stream output)
    {
        using var writer = new CanonicalUtf8Writer(output);
        writer.WriteAscii("{\"contractVersions\":"u8);
        writer.WriteRaw(CanonicalJson.CanonicalizeToUtf8(
            JsonSerializer.Serialize(AnswerOperations.VersionsWithoutAnswers(proposal))));

        writer.WriteAscii(",\"operations\":["u8);
        var firstOp = true;
        foreach (var operation in proposal.Operations)
        {
            if (AnswerOperations.IsAnswer(operation)) continue;
            if (!firstOp) writer.WriteByte((byte)',');
            firstOp = false;
            WriteCanonicalOperation(writer, operation);
        }
        writer.WriteByte((byte)']');

        if (proposal.Requires.Count > 0)
        {
            writer.WriteAscii(",\"requires\":"u8);
            var ids = new string[proposal.Requires.Count];
            for (var i = 0; i < ids.Length; i++) ids[i] = proposal.Requires[i].Value;
            Array.Sort(ids, Utf8Ordinal.Compare);
            writer.WriteStringArray(ids);
        }

        writer.WriteByte((byte)'}');
    }

    private static void WriteCanonicalOperation(CanonicalUtf8Writer writer, OperationEnvelope operation)
    {
        // RFC 8785 order: after, dependsOn, entityId, kind, operationId, placement, storageIdOverride, target.
        writer.WriteByte((byte)'{');
        var first = true;

        if (operation.After is { } after)
        {
            writer.WriteAscii("\"after\":"u8);
            writer.WriteRaw(CanonicalizeFragment(after.GetRawText()));
            first = false;
        }

        if (operation.DependsOn.Count > 0)
        {
            if (!first) writer.WriteByte((byte)',');
            writer.WriteAscii("\"dependsOn\":"u8);
            var ids = new string[operation.DependsOn.Count];
            for (var i = 0; i < ids.Length; i++) ids[i] = operation.DependsOn[i].OperationId.Value;
            Array.Sort(ids, Utf8Ordinal.Compare);
            writer.WriteStringArray(ids);
            first = false;
        }

        if (operation.EntityId is { } entityId)
        {
            if (!first) writer.WriteByte((byte)',');
            writer.WriteAscii("\"entityId\":"u8);
            writer.WriteCanonicalString(entityId.Value);
            first = false;
        }

        if (!first) writer.WriteByte((byte)',');
        writer.WriteAscii("\"kind\":"u8);
        writer.WriteCanonicalString(operation.Kind);

        writer.WriteAscii(",\"operationId\":"u8);
        writer.WriteCanonicalString(operation.OperationId.Value);

        if (operation.Placement is { } placement)
        {
            writer.WriteAscii(",\"placement\":{"u8);
            var hasAfter = false;
            if (placement.After is { } placementAfter)
            {
                writer.WriteAscii("\"after\":"u8);
                writer.WriteCanonicalString(placementAfter.Value);
                hasAfter = true;
            }
            if (placement.Before is { } placementBefore)
            {
                if (hasAfter) writer.WriteByte((byte)',');
                writer.WriteAscii("\"before\":"u8);
                writer.WriteCanonicalString(placementBefore.Value);
            }
            writer.WriteByte((byte)'}');
        }

        if (operation.StorageIdOverride is { } storageIdOverride)
        {
            writer.WriteAscii(",\"storageIdOverride\":"u8);
            writer.WriteCanonicalString(storageIdOverride.Value);
        }

        if (operation.Target is { } target)
        {
            writer.WriteAscii(",\"target\":"u8);
            writer.WriteCanonicalString(target.Value);
        }

        writer.WriteByte((byte)'}');
    }

    private sealed class CanonicalUtf8Writer(Stream output) : IDisposable
    {
        private readonly byte[] _buffer = new byte[16384];
        private int _position;

        public void WriteByte(byte value)
        {
            if (_position == _buffer.Length) Flush();
            _buffer[_position++] = value;
        }

        public void WriteAscii(ReadOnlySpan<byte> bytes) => WriteRaw(bytes);

        public void WriteRaw(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length == 0) return;
            if (_position + bytes.Length <= _buffer.Length)
            {
                bytes.CopyTo(_buffer.AsSpan(_position));
                _position += bytes.Length;
                return;
            }
            Flush();
            if (bytes.Length >= _buffer.Length)
            {
                output.Write(bytes);
                return;
            }
            bytes.CopyTo(_buffer);
            _position = bytes.Length;
        }

        public void WriteStringArray(string[] values)
        {
            WriteByte((byte)'[');
            for (var i = 0; i < values.Length; i++)
            {
                if (i > 0) WriteByte((byte)',');
                WriteCanonicalString(values[i]);
            }
            WriteByte((byte)']');
        }

        public void WriteCanonicalString(string value)
        {
            if (!IsPlainJsonAscii(value))
            {
                WriteRaw(CanonicalizeFragment(JsonSerializer.Serialize(value)));
                return;
            }
            WriteByte((byte)'"');
            foreach (var c in value) WriteByte((byte)c);
            WriteByte((byte)'"');
        }

        private static bool IsPlainJsonAscii(ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (c is < ' ' or > '~' or '"' or '\\')
                    return false;
            }
            return true;
        }

        private void Flush()
        {
            if (_position == 0) return;
            output.Write(_buffer, 0, _position);
            _position = 0;
        }

        public void Dispose() => Flush();
    }

    // jsoncanonicalizer requires an object or array root, so wrap scalar values.
    private static ReadOnlySpan<byte> CanonicalizeFragment(string rawJson)
    {
        var wrapped = CanonicalJson.CanonicalizeToUtf8("[" + rawJson + "]");
        return wrapped.AsSpan(1, wrapped.Length - 2);
    }

    private static void WriteOperation(Utf8JsonWriter writer, OperationEnvelope operation)
    {
        writer.WriteStartObject();

        writer.WriteString("operationId", operation.OperationId.Value);
        writer.WriteString("kind", operation.Kind);

        if (operation.EntityId is { } entityId)
            writer.WriteString("entityId", entityId.Value);

        if (operation.Target is { } target)
            writer.WriteString("target", target.Value);

        if (operation.After is { } after)
        {
            writer.WritePropertyName("after");
            after.WriteTo(writer);
        }

        if (operation.Placement is { } placement)
        {
            writer.WriteStartObject("placement");
            if (placement.After is { } placementAfter)
                writer.WriteString("after", placementAfter.Value);
            if (placement.Before is { } placementBefore)
                writer.WriteString("before", placementBefore.Value);
            writer.WriteEndObject();
        }

        if (operation.DependsOn.Count > 0)
        {
            writer.WriteStartArray("dependsOn");
            foreach (var id in operation.DependsOn.Select(d => d.OperationId).OrderBy(x => x, CanonicalId.SpellingOrder))
                writer.WriteStringValue(id.Value);
            writer.WriteEndArray();
        }

        if (operation.StorageIdOverride is { } storageIdOverride)
            writer.WriteString("storageIdOverride", storageIdOverride.Value);

        writer.WriteEndObject();
    }
}
