using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// One entry to tag. <c>At</c> labels it in refusals, such as "line 7" of an entry list file.
/// </summary>
public sealed record AttributedEntry(CanonicalId Entry, string? At = null);

/// <summary>The tag to write (null to remove <paramref name="ReplaceTag"/>), optional tag to replace, the entries, and the analysis writing system; omitted uses the default.</summary>
public sealed record SetEntryAttributionIntent(
    AttributionTag? Tag, IReadOnlyList<AttributedEntry> Entries, string? AnalysisWritingSystem = null,
    AttributionTag? ReplaceTag = null);

/// <summary>Reads a closed intent <c>{ "tag"?, "replaceTag"?, "analysisWs"?, "entries": [ { "entry", "at"? } ] }</c>.</summary>
public static class SetEntryAttributionIntentParser
{
    private const string ConstructName = "SetEntryAttribution";

    /// <summary>Requires either <c>tag</c> or <c>replaceTag</c> and at least one entry, collecting every bad entry into one refusal.</summary>
    public static SetEntryAttributionIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "tag", "replaceTag", "analysisWs", "entries");
        var replaceTag = authored.TryGetProperty("replaceTag", out var replaceProp) && replaceProp.ValueKind != JsonValueKind.Null
            ? AttributionTag.Parse(SoundSystemIntentParsing.Text(authored, "replaceTag"), ConstructName)
            : null;
        AttributionTag? tag = null;
        if (authored.TryGetProperty("tag", out var tagProp) && tagProp.ValueKind != JsonValueKind.Null)
        {
            var rawTag = SoundSystemIntentParsing.Text(authored, "tag");
            if (rawTag.Length == 0)
            {
                if (replaceTag is null)
                    throw Refuse("empty 'tag' requires 'replaceTag' to remove a tag.");
            }
            else
            {
                tag = AttributionTag.Parse(rawTag, ConstructName);
            }
        }
        else if (replaceTag is null)
        {
            throw Refuse("'tag' is required unless 'replaceTag' is given.");
        }
        var analysisWs = authored.TryGetProperty("analysisWs", out _) ? SoundSystemIntentParsing.Text(authored, "analysisWs") : null;
        if (analysisWs is not null && string.IsNullOrWhiteSpace(analysisWs))
            throw Refuse("'analysisWs' must name a writing system.");
        var entries = new List<AttributedEntry>();
        var problems = new List<string>();
        var seen = new Dictionary<CanonicalId, string>();
        foreach (var (item, number) in SoundSystemIntentParsing.Array(authored, "entries").Select((item, index) => (item, index + 1)))
        {
            string? at = null;
            try
            {
                SoundSystemIntentParsing.Object(item, ConstructName + $" entry {number}", "entry", "at");
                at = item.TryGetProperty("at", out _) ? SoundSystemIntentParsing.Text(item, "at") : null;
                var entry = SoundSystemIntentParsing.Id(item, "entry");
                var label = Label(number, at);
                if (seen.TryGetValue(entry, out var first)) throw Refuse($"{label} repeats {first}.");
                seen[entry] = label;
                entries.Add(new AttributedEntry(entry, at));
            }
            catch (ContractParseException failure)
            {
                problems.Add(Label(number, at) + ": " + Strip(failure.Message));
            }
        }
        if (problems.Count > 0) throw Refuse(Summarize(problems));
        if (entries.Count == 0) throw Refuse("'entries' needs at least one entry.");
        return new SetEntryAttributionIntent(tag, entries, analysisWs, replaceTag);
    }

    /// <summary>
    /// Reads an entry list, one entry per line, into an intent. A line is an entry id or a FieldWorks GUID; blank lines
    /// and lines starting with <c>#</c> are skipped. Every unreadable line is reported once, with its line number.
    /// </summary>
    public static JsonElement FromList(string list, string? tag, string? analysisWs = null, string? replaceTag = null)
    {
        var entries = new List<object>();
        var problems = new List<string>();
        var number = 0;
        foreach (var raw in list.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (Guid.TryParseExact(line, "D", out var guid)) line = CanonicalId.FromGuid(guid).Value;
            else if (!CanonicalId.TryParse(line, out _))
            {
                problems.Add($"line {number}: '{line}' is neither an entry id nor a GUID.");
                continue;
            }
            entries.Add(new { entry = line, at = $"line {number}" });
        }
        if (problems.Count > 0) throw Refuse(Summarize(problems));
        var payload = new Dictionary<string, object> { ["entries"] = entries };
        if (tag is not null) payload["tag"] = tag;
        if (replaceTag is not null) payload["replaceTag"] = replaceTag;
        if (analysisWs is not null) payload["analysisWs"] = analysisWs;
        return JsonSerializer.SerializeToElement(payload);
    }

    internal static string Label(int number, string? at) => $"entry {number}" + (at is null ? string.Empty : $" ({at})");

    internal static string Summarize(IReadOnlyList<string> problems, int shown = 20) =>
        $"{problems.Count} problem(s):\n  " + string.Join("\n  ", problems.Take(shown)) +
        (problems.Count > shown ? $"\n  ... and {problems.Count - shown} more." : string.Empty);

    private static string Strip(string message) => message.StartsWith($"'{ConstructName}': ", StringComparison.Ordinal)
        ? message[($"'{ConstructName}': ").Length..] : message;

    private static ContractParseException Refuse(string message) => new($"'{ConstructName}': {message}");
}

/// <summary>
/// Stages one <c>lexical/lexEntry/appendBibliography</c> per entry that does not yet carry the tag, or one
/// <c>lexical/lexEntry/replaceBibliography</c> per entry when replacing or removing an existing tag.
/// </summary>
public static class SetEntryAttributionComposer
{
    private const string ConstructName = "SetEntryAttribution";
    private const string Separator = "; ";
    private const string Rationale =
        "Record the source, revision and licence of this entry in its Bibliography, so the Attribution stays with the " +
        "data when the project is exported. Text the Bibliography already holds is kept.";
    private const string ReplaceRationale =
        "Replace an Attribution tag in this entry's Bibliography while keeping every other tag and run intact.";
    private const string RemoveRationale =
        "Remove a wrong Attribution tag from this entry's Bibliography while keeping every other tag and run intact.";

    /// <summary>Resolves every entry first, so one refusal names all the unknown entries, missing old tags and licence clashes together.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetEntryAttributionIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.Tag is null && intent.ReplaceTag is null)
            throw new ContractParseException($"'{ConstructName}': 'tag' is required unless 'replaceTag' is given.");
        var mint = mintId ?? (() => CanonicalId.Mint());
        var ws = AttributionTag.AnalysisWritingSystem(cache, intent.AnalysisWritingSystem, ConstructName);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var operations = new List<OperationEnvelope>();
        var problems = new List<string>();
        for (var number = 1; number <= intent.Entries.Count; number++)
        {
            var item = intent.Entries[number - 1];
            var label = SetEntryAttributionIntentParser.Label(number, item.At);
            if (!repository.TryGetObject(item.Entry.ToGuid(), out var found) || found is not ILexEntry entry)
            {
                problems.Add($"{label}: '{item.Entry.Value}' is not a lexical entry of this project.");
                continue;
            }
            try
            {
                if (intent.ReplaceTag is { } oldTag)
                {
                    var targetWs = FindWritingSystemHolding(cache, entry.Bibliography, oldTag.Text, intent.AnalysisWritingSystem, ws);
                    if (targetWs is null)
                    {
                        problems.Add($"{label}: Bibliography does not hold '{oldTag.Text}'.");
                        continue;
                    }
                    if (intent.Tag is { } replacement && replacement.Text == oldTag.Text) continue;
                    var newText = intent.Tag?.Text ?? string.Empty;
                    if (intent.Tag is { } newTag)
                        CheckReplacementLicenceClash(cache, entry.Bibliography, oldTag, newTag);
                    operations.Add(new OperationEnvelope(mint(), AttributionOperationKinds.ReplaceInBibliography,
                        target: item.Entry, after: JsonSerializer.SerializeToElement(new { ws = targetWs, oldText = oldTag.Text, newText }),
                        rationale: newText.Length == 0 ? RemoveRationale : ReplaceRationale));
                    continue;
                }
                var tag = intent.Tag!;
                if (tag.IsInAnyAnalysisAlternative(cache, entry.Bibliography, string.Empty)) continue;
                operations.Add(new OperationEnvelope(mint(), AttributionOperationKinds.AppendToBibliography,
                    target: item.Entry, after: JsonSerializer.SerializeToElement(new { ws, text = tag.Text, separator = Separator }),
                    rationale: Rationale));
            }
            catch (InvalidOperationException failure)
            {
                problems.Add($"{label}: {failure.Message}");
            }
        }
        if (problems.Count > 0)
            throw new ContractParseException($"'{ConstructName}': " + SetEntryAttributionIntentParser.Summarize(problems));
        return operations;
    }

    private static string? FindWritingSystemHolding(LcmCache cache, SIL.LCModel.Core.KernelInterfaces.ITsMultiString field,
        string exactTag, string? requestedWs, string defaultWs)
    {
        var candidates = requestedWs is not null
            ? [requestedWs]
            : cache.ServiceLocator.WritingSystems.AnalysisWritingSystems
                .Select(system => system.Id)
                .OrderBy(id => id == defaultWs ? 0 : 1)
                .ToArray();
        foreach (var id in candidates)
        {
            var text = field.get_String(cache.WritingSystemFactory.GetWsFromStr(id))?.Text ?? string.Empty;
            if (AttributionAppendPayload.Holds(text, exactTag)) return id;
        }
        return null;
    }

    private static void CheckReplacementLicenceClash(LcmCache cache, SIL.LCModel.Core.KernelInterfaces.ITsMultiString field,
        AttributionTag oldTag, AttributionTag newTag)
    {
        foreach (var system in cache.ServiceLocator.WritingSystems.AnalysisWritingSystems)
        {
            var text = field.get_String(cache.WritingSystemFactory.GetWsFromStr(system.Id))?.Text ?? string.Empty;
            foreach (var part in text.Split([';', '\n', '\u2028']))
            {
                var piece = part.Trim();
                if (piece == oldTag.Text || !AttributionTag.TryParse(piece, out var found) || found.Key != newTag.Key) continue;
                if (found.Licence != newTag.Licence)
                    throw new InvalidOperationException(
                        $"The field already says '{found.Text}' for {newTag.Key}; this tag says '{newTag.Text}'. " +
                        "Which licence applies is for a person to decide, so Motif will not state both.");
            }
        }
    }
}
