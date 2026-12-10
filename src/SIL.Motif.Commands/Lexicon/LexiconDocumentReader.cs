using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIL.Motif.Commands.Lexicon;

/// <summary>The reason a document is refused, with the code it carries.</summary>
internal sealed class LexiconDocumentException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Reads a lexicon document of schema version 2 only, as PanGloss's own reader does (serde
/// <c>deny_unknown_fields</c> at every level, camelCase keys, no reader for version 1).
/// </summary>
internal static partial class LexiconDocumentReader
{
    private const int Version = 2;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    [GeneratedRegex("^sig_[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SignatureId();

    [GeneratedRegex("^pgl_[A-Za-z0-9_-]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex EntryId();

    /// <summary>Reads <paramref name="text"/>, or throws a <see cref="LexiconDocumentException"/> naming what is wrong.</summary>
    public static LexiconDocument Read(string text)
    {
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(text); }
        catch (JsonException exception) { throw Invalid("The file is not JSON: " + exception.Message); }
        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw Invalid("The document must be a JSON object.");
            if (!parsed.RootElement.TryGetProperty("schemaVersion", out var version))
                throw Invalid("The document has no schemaVersion.");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != Version)
                throw new LexiconDocumentException(Contract.Commands.RefusalCodes.LexiconDocumentSchemaUnsupported,
                    $"The document's schemaVersion is {version.GetRawText()}; Motif reads only schemaVersion {Version}. Export the lexicon again from a current PanGloss.");
            LexiconDocument document;
            try { document = parsed.RootElement.Deserialize<LexiconDocument>(Options)!; }
            catch (JsonException exception) { throw Invalid(exception.Message); }
            Check(document);
            return document;
        }
    }

    /// <summary>The .NET GUID of a <c>pgl_</c> entry id: its 16 bytes, written in order.</summary>
    public static Guid EntryGuid(string id)
    {
        var body = id["pgl_".Length..];
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var bytes = new byte[16];
        var written = 0;
        uint accumulator = 0;
        var bits = 0;
        foreach (var letter in body)
        {
            accumulator = (accumulator << 6) | (uint)alphabet.IndexOf(letter, StringComparison.Ordinal);
            bits += 6;
            if (bits < 8) continue;
            bits -= 8;
            if (written < 16) bytes[written++] = (byte)((accumulator >> bits) & 255);
        }
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return Guid.ParseExact(hex, "N");
    }

    private static void Check(LexiconDocument document)
    {
        foreach (var signature in document.Signatures)
        {
            if (!SignatureId().IsMatch(signature.Id)) throw Invalid($"Signature id '{signature.Id}' is not sig_ and 64 lowercase hex digits.");
            foreach (var feature in signature.Features) CheckFeature(feature, signature.Id);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in document.Entries)
        {
            if (!seen.Add(entry.Id)) throw Invalid($"Entry id '{entry.Id}' occurs twice.");
            if (!EntryId().IsMatch(entry.Id) || Reencoded(entry.Id) != entry.Id)
                throw Invalid($"Entry id '{entry.Id}' is not pgl_ and a canonical 22-character base64url id.");
            if (entry.Signatures.Any(id => !SignatureId().IsMatch(id)))
                throw Invalid($"Entry '{entry.Id}' names a signature id that is not sig_ and 64 lowercase hex digits.");
            CheckAuthority(entry.Authority, entry.Id);
            CheckState(entry.State, entry.Id);
        }
    }

    private static string Reencoded(string id)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var bytes = Convert.FromHexString(EntryGuid(id).ToString("N"));
        var output = new System.Text.StringBuilder("pgl_");
        uint accumulator = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            accumulator = (accumulator << 8) | value;
            bits += 8;
            while (bits >= 6) { bits -= 6; output.Append(alphabet[(int)((accumulator >> bits) & 63)]); }
        }
        if (bits > 0) output.Append(alphabet[(int)((accumulator << (6 - bits)) & 63)]);
        return output.ToString();
    }

    private static void CheckFeature(CanonicalFeature feature, string at)
    {
        var (tag, body) = OneKey(feature.Value, "a feature value", at, "symbolic", "complex");
        if (body.ValueKind != JsonValueKind.Array) throw Invalid($"Signature '{at}': a {tag} feature value must be an array.");
        foreach (var item in body.EnumerateArray())
        {
            if (tag == "symbolic") _ = item.Deserialize<AuthoredRef>(Options) ?? throw Invalid("A symbolic value is null.");
            else CheckFeature(item.Deserialize<CanonicalFeature>(Options) ?? throw Invalid("A complex value is null."), at);
        }
    }

    private static void CheckAuthority(JsonElement authority, string at)
    {
        if (authority.ValueKind == JsonValueKind.String)
        {
            if (authority.GetString() != "supplied") throw Invalid($"Entry '{at}': authority '{authority.GetString()}' is not supplied.");
            return;
        }
        var (_, body) = OneKey(authority, "authority", at, "suppliedOverride");
        CheckFields(body, at, "the suppliedOverride authority", ["officialEntryId"], ["note"]);
    }

    private static void CheckState(JsonElement state, string at)
    {
        if (state.ValueKind == JsonValueKind.String)
        {
            if (state.GetString() != "active") throw Invalid($"Entry '{at}': state '{state.GetString()}' is not active.");
            return;
        }
        var (tag, body) = OneKey(state, "state", at, "inactive", "superseded");
        if (tag == "inactive") CheckFields(body, at, "the inactive state", ["diagnostics"], []);
        else CheckFields(body, at, "the superseded state", ["officialEntryId"], []);
    }

    private static (string Tag, JsonElement Body) OneKey(JsonElement value, string what, string at, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid($"'{at}': {what} must be a tagged object or its unit name.");
        var properties = value.EnumerateObject().ToArray();
        if (properties.Length != 1 || !allowed.Contains(properties[0].Name, StringComparer.Ordinal))
            throw Invalid($"'{at}': {what} must have exactly one key of {string.Join(", ", allowed)}.");
        return (properties[0].Name, properties[0].Value);
    }

    private static void CheckFields(JsonElement body, string at, string what, string[] required, string[] optional)
    {
        if (body.ValueKind != JsonValueKind.Object) throw Invalid($"'{at}': {what} must be an object.");
        foreach (var property in body.EnumerateObject())
            if (!required.Contains(property.Name, StringComparer.Ordinal) && !optional.Contains(property.Name, StringComparer.Ordinal))
                throw Invalid($"'{at}': {what} has the unknown field '{property.Name}'.");
        foreach (var name in required)
            if (!body.TryGetProperty(name, out _)) throw Invalid($"'{at}': {what} lacks '{name}'.");
    }

    private static LexiconDocumentException Invalid(string message) =>
        new(Contract.Commands.RefusalCodes.LexiconDocumentInvalid, message);
}
