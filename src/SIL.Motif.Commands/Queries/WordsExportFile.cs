using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;

namespace SIL.Motif.Commands.Queries;

/// <summary>Writes and reads the words export: JSONL, a header line and one line per word.</summary>
internal static class WordsExportFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowOutOfOrderMetadataProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Writes the export to <paramref name="writer"/> line by line: the header, then each word, one JSON object per line.</summary>
    public static void Write(TextWriter writer, ExportHeader header, IEnumerable<WordsExportWord> words)
    {
        writer.Write(JsonSerializer.Serialize(header, Json));
        writer.Write('\n');
        foreach (var word in words)
        {
            writer.Write(JsonSerializer.Serialize(Written(word), Json));
            writer.Write('\n');
        }
    }

    // A plain reading's list repeats its morphs, so the word says only when no list was recorded at all.
    private static WordsExportWord Written(WordsExportWord word) => word with
    {
        RepeatsUnrecorded = word.Readings.Any(reading => reading.Reading.Occurrences is null) ? true : null,
        Readings = [.. word.Readings.Select(exported => ShownMorphs.Adds(exported.Reading)
            ? exported : exported with { Reading = exported.Reading with { Occurrences = null } })],
    };

    /// <summary>The header of an export written by this build.</summary>
    public static ExportHeader HeaderOf(string grammarDigest, string at, string source, string? where, string? sample, int words, string? projectGuid) =>
        new(WordsExportFormat.Marker, WordsExportFormat.Version, MotifProductVersion.DisplayText, grammarDigest, at, source, where, sample, words, projectGuid,
            RecordsRepeats: true);

    /// <summary>What a read export holds.</summary>
    public sealed record Content(ExportHeader Header, IReadOnlyDictionary<string, WordsExportWord> Words);

    /// <summary>
    /// Reads an export a line at a time, refusing one that is not an export, is of another version, was written for another project
    /// than <paramref name="projectGuid"/> (when both are known), or lacks what the comparison needs.
    /// </summary>
    public static Content Read(string path, string? projectGuid = null)
    {
        try
        {
            using var lines = File.ReadLines(path, Encoding.UTF8).Select((text, position) => (Text: text, Number: position + 1)).Where(line => !string.IsNullOrWhiteSpace(line.Text)).GetEnumerator();
            return ReadLines(path, projectGuid, lines);
        }
        catch (QueryRefusalException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { throw Unreadable($"The export '{path}' cannot be read: {exception.Message}"); }
    }

    private static Content ReadLines(string path, string? projectGuid, IEnumerator<(string Text, int Number)> lines)
    {
        if (!lines.MoveNext()) throw Unreadable($"The export '{path}' is empty.");
        var first = lines.Current.Text;
        JsonElement head;
        try { head = JsonDocument.Parse(first).RootElement.Clone(); }
        catch (JsonException) { throw NotAnExport(path); }
        if (head.ValueKind != JsonValueKind.Object || !head.TryGetProperty("export", out var marker) || marker.GetString() != WordsExportFormat.Marker) throw NotAnExport(path);
        var build = head.TryGetProperty("build", out var buildValue) && buildValue.ValueKind == JsonValueKind.String ? buildValue.GetString()! : "an unnamed build";
        if (!head.TryGetProperty("version", out var versionValue) || versionValue.ValueKind != JsonValueKind.Number || !versionValue.TryGetInt32(out var version) || version != WordsExportFormat.Version)
            throw new QueryRefusalException(new Refusal(RefusalCodes.QueryExportVersion, FailureReason.InvalidArgument,
                $"The export '{path}' was written by {build} in layout version {(versionValue.ValueKind == JsonValueKind.Number ? versionValue.GetRawText() : "none")}; this build reads version {WordsExportFormat.Version}. " +
                $"Re-export the words file (`query words --format export`) with this build, or read it with {build}.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["build"] = build, ["file"] = path, ["next"] = WriteCommand }));
        ExportHeader? header;
        try { header = head.Deserialize<ExportHeader>(Json); }
        catch (JsonException exception) { throw Missing(path, build, "a header field: " + exception.Message); }
        if (projectGuid is not null && header?.ProjectGuid is { } exportGuid && !string.Equals(exportGuid, projectGuid, StringComparison.OrdinalIgnoreCase))
            throw Unreadable($"The export '{path}' was written by {build} for project {exportGuid}; this query reads project {projectGuid}, so every word would read as changed. Write an export of this project: query words --project <fwdata> --at <state> --out <file> --format export.", build);
        var missingHeader = new[] { ("grammarDigest", header?.GrammarDigest), ("at", header?.At), ("in", header?.In), ("build", header?.Build) }
            .Where(pair => string.IsNullOrWhiteSpace(pair.Item2)).Select(pair => pair.Item1).ToList();
        if (header is null || missingHeader.Count > 0) throw Missing(path, build, "header " + string.Join(", ", missingHeader));
        var words = new Dictionary<string, WordsExportWord>(StringComparer.Ordinal);
        while (lines.MoveNext())
        {
            var index = lines.Current.Number - 1;
            WordsExportWord? word;
            try { word = JsonSerializer.Deserialize<WordsExportWord>(lines.Current.Text, Json); }
            catch (JsonException exception) { throw Unreadable($"Line {index + 1} of the export '{path}' (written by {build}) is not a word: {exception.Message}", build); }
            if (word?.Form is null || word.State is null || word.Readings is null) throw Missing(path, build, $"form, state or readings on line {index + 1}");
            foreach (var reading in word.Readings)
            {
                if (reading?.Reading?.Morphs is null || reading.Reading.Identity is null || reading.IdentityByMorphs is null || reading.EntryByMorphs is null)
                    throw Missing(path, build, $"a reading's morphs or identity digests on line {index + 1}");
                if (reading.EntryByMorphs.Count != reading.Reading.Morphs.Count)
                    throw Missing(path, build, $"a reading's entryByMorphs on line {index + 1}");
                if (reading.Reading.Morphs.Any(morph => morph is null || morph.Form is null || morph.Msa is null || morph.Text is null || !ValidPlace(morph.Place)))
                    throw Missing(path, build, $"a morph's form, msa, text or place on line {index + 1}");
            }
            if (!words.TryAdd(word.Form, word)) throw Unreadable($"Line {index + 1} of the export '{path}' (written by {build}) repeats the word '{word.Form}'.", build);
        }
        if (words.Count != header.Words)
            throw Missing(path, build, $"words: the header counts {header.Words} and the file holds {words.Count}, so it was cut short");
        return new Content(header, words);
    }

    private static bool ValidPlace(MorphPlace? place) => place switch
    {
        MorphPlace.Placed placed => placed.Spans is not null,
        MorphPlace.Unplaced unplaced => unplaced.Reason is not null,
        MorphPlace.Unrecorded => true,
        _ => false,
    };

    private const string WriteCommand = "motif query words --project <fwdata> --at <state> --out <file> --format export";

    private static QueryRefusalException Unreadable(string message, string? build = null)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = WriteCommand };
        if (build is not null) facts["build"] = build;
        return new(new Refusal(RefusalCodes.QueryExportUnreadable, FailureReason.InvalidArgument, message, facts));
    }

    private static QueryRefusalException Missing(string path, string build, string what) =>
        Unreadable($"The export '{path}' was written by {build} and lacks {what}, which the comparison needs. Write it again: query words --at <state> --out <file> --format export.", build);

    private static QueryRefusalException NotAnExport(string path) =>
        Unreadable($"'{path}' is not a words export: its first line is not the export header. An export from a build before --format export cannot be read and nothing converts it; write a new one with a build that has it: query words --at <state> --out <file> --format export.");
}

/// <summary>An export's words as the readings a <c>--vs</c> comparison reads, under one <see cref="SignatureForm"/>.</summary>
internal sealed class ExportReadings(WordsExportFile.Content export, SignatureForm form) : IReadingSource
{
    public WordReadings? Get(string word) => export.Words.TryGetValue(word, out var found) ? Convert(found) : null;

    private WordReadings Convert(WordsExportWord word) => new(word.State, [.. word.Readings.Select(exported =>
    {
        var byMorphs = form == SignatureForm.Morphs;
        var morphs = exported.Reading.Morphs.Select((morph, at) => morph with
        {
            Entry = byMorphs ? exported.EntryByMorphs[at] ?? morph.Entry : morph.Entry,
        }).ToList();
        var occurrences = exported.Reading.Occurrences;
        if (occurrences is null && export.Header.RecordsRepeats == true && word.RepeatsUnrecorded != true)
            occurrences = [[.. morphs.Select(morph => new ShownMorph(morph.Form, morph.Msa, morph.InflType, morph.GuessedString))]];
        return new WordReading(morphs, exported.Reading.Signature, byMorphs ? exported.IdentityByMorphs : exported.Reading.Identity,
            byMorphs ? ParsedReadings.ShapeOf(morphs) : null, Occurrences: occurrences,
            SplitOfListedEntry: exported.Reading.SplitOfListedEntry);
    })]);

    /// <summary>What the export covers of these words; a word it lacks counts as having no answer.</summary>
    public ReadingsReport Report(IReadOnlyList<string> words)
    {
        int capped = 0, memoryCapped = 0, timedOut = 0, cappedAndTimedOut = 0, failed = 0, unsegmentable = 0, absent = 0, notParsed = 0;
        foreach (var word in words)
        {
            var found = Get(word);
            switch (found?.State)
            {
                case null: absent++; failed++; break;
                case ReadingStates.Capped: capped++; break;
                case ReadingStates.MemoryCapped: memoryCapped++; break;
                case ReadingStates.TimedOut: timedOut++; break;
                case ReadingStates.CappedAndTimedOut: cappedAndTimedOut++; break;
                case ReadingStates.Failed: failed++; break;
                case ReadingStates.Unsegmentable: unsegmentable++; break;
                case ReadingStates.NotParsed: notParsed++; break;
            }
        }
        var complete = capped + memoryCapped + timedOut + cappedAndTimedOut + failed + notParsed == 0;
        var parts = new List<string>();
        if (absent + capped + memoryCapped + timedOut + cappedAndTimedOut + failed > 0)
            parts.Add(memoryCapped == 0 && cappedAndTimedOut == 0
                ? $"The export, written by {export.Header.Build}: {absent} of these words are not in it, {capped} stopped at the work limit or compound depth and {timedOut} at the word timeout."
                : $"The export, written by {export.Header.Build}: {absent} of these words are not in it, {capped} stopped at the work limit or compound depth, {memoryCapped} at the memory limit, {timedOut} at the word timeout and {cappedAndTimedOut} at both the work limit and the word timeout.");
        if (notParsed > 0)
            parts.Add($"{notParsed} words in the export were not parsed due to a max-words limit.");
        return new ReadingsReport(complete, words.Count, capped, timedOut, failed, unsegmentable, 0, "export",
            parts.Count == 0 ? null : string.Join(" ", parts), notParsed, memoryCapped, cappedAndTimedOut);
    }
}
