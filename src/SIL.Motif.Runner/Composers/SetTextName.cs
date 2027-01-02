using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Sets a Text's title and/or abbreviation in a named writing system without replacing the Text.</summary>
public sealed record SetTextNameIntent(CanonicalId Text, string WritingSystem, string? Title = null, string? Abbreviation = null);

/// <summary>Reads a <see cref="SetTextNameIntent"/> and lowers it to its single rename operation.</summary>
public static class SetTextNameComposer
{
    private const string Construct = "SetTextName";

    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Key used so a later rename of the same Text in the same writing system replaces an earlier one in a batch.</summary>
    public static string? ReplacementKey(JsonElement authored)
    {
        if (authored.ValueKind != JsonValueKind.Object) return null;
        if (!authored.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String) return null;
        if (!authored.TryGetProperty("ws", out var ws) || ws.ValueKind != JsonValueKind.String) return null;
        return text.GetString()!.Trim().ToLowerInvariant() + "\0" + ws.GetString()!.Trim();
    }

    /// <summary>Reads and validates the closed intent.</summary>
    public static SetTextNameIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, Construct, "text", "ws", "title", "abbreviation");
        var text = SoundSystemIntentParsing.Id(authored, "text");
        var ws = SoundSystemIntentParsing.Text(authored, "ws").Trim();
        if (ws.Length == 0)
            throw new ArgumentException($"'{Construct}': 'ws' must be a non-empty writing system tag.");

        string? title = null;
        if (authored.TryGetProperty("title", out var titleElement))
        {
            if (titleElement.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"'{Construct}': 'title' must be text.");
            title = titleElement.GetString()!.Trim();
            if (title.Length == 0)
                throw new ArgumentException($"'{Construct}': 'title' must not be empty.");
        }

        string? abbreviation = null;
        if (authored.TryGetProperty("abbreviation", out var abbrevElement))
        {
            if (abbrevElement.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"'{Construct}': 'abbreviation' must be text.");
            abbreviation = abbrevElement.GetString()!.Trim();
        }

        if (title is null && abbreviation is null)
            throw new ArgumentException($"'{Construct}': specify 'title', 'abbreviation', or both.");

        return new SetTextNameIntent(text, ws, title, abbreviation);
    }

    /// <summary>Lowers the intent to one parse-neutral <c>texts/text/setName</c> operation.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetTextNameIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        ReferenceFieldLowering.Resolve<IText>(cache, intent.Text, Construct);
        CreateTextHandler.Handle(cache, intent.WritingSystem, Construct);

        var after = JsonSerializer.SerializeToElement(new
        {
            ws = intent.WritingSystem,
            title = intent.Title,
            abbreviation = intent.Abbreviation,
        }, PayloadOptions);
        TextNamePayload.Parse(after);
        return
        [
            new(CanonicalId.Mint(), LangProjectTextsNameOperationKinds.Set, target: intent.Text,
                after: after, rationale: "Authored by the SetTextName composer."),
        ];
    }
}
