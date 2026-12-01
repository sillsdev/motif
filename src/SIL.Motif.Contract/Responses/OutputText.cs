using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The one place text becomes what a person or agent reads. Motif matches in NFD, as FieldWorks does, and shows in
/// NFC (ADR 0037): composed text is what people type, paste and search for, so every boundary a person or agent
/// sees (JSON, files Motif writes, display) passes its text through here. Internal keys stay NFD.
/// </summary>
public static class OutputText
{
    /// <summary>The text in NFC, unchanged when it already is.</summary>
    public static string Nfc(string text) => text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);

    /// <summary>
    /// Rewrites every string of a JSON tree to NFC, in place, and returns it. A node built by hand keeps the text it
    /// was given, so a tree about to be shown goes through here.
    /// </summary>
    public static JsonNode? NfcTree(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var (name, child) in item.ToArray())
                {
                    if (child is JsonValue value && value.TryGetValue<string>(out var text)) item[name] = Nfc(text);
                    else NfcTree(child);
                }
                break;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is JsonValue value && value.TryGetValue<string>(out var text)) list[index] = Nfc(text);
                    else NfcTree(list[index]);
                }
                break;
        }
        return node;
    }

    // A run of JSON \uXXXX escapes, not preceded by an escaped backslash.
    private static readonly Regex EscapedRun = new(@"(?<!\\)((?:\\\\)*)((?:\\u[0-9A-Fa-f]{4})+)", RegexOptions.Compiled);

    /// <summary>
    /// Text as a person or agent reads it: composed characters written literally, and composed characters inside
    /// JSON \uXXXX escapes, are made NFC; text that is already NFC comes back unchanged.
    /// </summary>
    public static string Display(string text)
    {
        if (text.Length == 0) return text;
        var literal = Nfc(text);
        if (literal.IndexOf("\\u", StringComparison.Ordinal) < 0) return literal;
        return EscapedRun.Replace(literal, match =>
        {
            var units = match.Groups[2].Value.Split(new[] { "\\u" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(hex => (char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
            // Only the non-ASCII stretches are composed; an ASCII escape such as \\u0022 stays as written.
            var pieces = new StringBuilder(match.Groups[1].Value);
            for (var start = 0; start < units.Length;)
            {
                var ascii = units[start] < 0x80;
                var end = start;
                while (end < units.Length && (units[end] < 0x80) == ascii) end++;
                var run = new string(units, start, end - start);
                if (!ascii) run = Nfc(run);
                foreach (var unit in run) pieces.Append(ascii || unit >= 0x80 ? "\\u" + ((int)unit).ToString("X4", CultureInfo.InvariantCulture) : unit.ToString());
                start = end;
            }
            var rewritten = pieces.ToString();
            return string.Equals(rewritten, match.Value, StringComparison.OrdinalIgnoreCase) ? match.Value : rewritten;
        });
    }

    /// <summary>A writer that shows everything written to it through <see cref="Display"/>.</summary>
    public static TextWriter Displaying(TextWriter inner) => inner is DisplayWriter ? inner : new DisplayWriter(inner);

    private sealed class DisplayWriter(TextWriter inner) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override IFormatProvider FormatProvider => inner.FormatProvider;
        // A lone character is passed through, so a separately written combining mark is not recomposed.
        public override void Write(char value) => inner.Write(value);
        public override void Write(string? value) => inner.Write(value is null ? null : Display(value));
        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
        public override void Write(ReadOnlySpan<char> buffer) => Write(new string(buffer));
        public override void WriteLine(string? value) => inner.WriteLine(value is null ? null : Display(value));
        public override void Flush() => inner.Flush();
    }

    /// <summary>The text in NFD, the form matching and keys use; accepts input in either form.</summary>
    public static string Nfd(string text) => text.IsNormalized(NormalizationForm.FormD) ? text : text.Normalize(NormalizationForm.FormD);
}

/// <summary>Writes every string as NFC and reads strings unchanged; add it to the options of any serializer whose output a person or agent sees.</summary>
public sealed class NfcStringJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(OutputText.Nfc(value));
}
