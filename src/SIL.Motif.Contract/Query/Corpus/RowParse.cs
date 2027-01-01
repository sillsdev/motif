using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>The parse of one word type as <c>+parse</c> shows it: the state, whether the readings can be all of them, the surface its spans index, and the readings.</summary>
/// <param name="State">One of <see cref="ReadingStates"/>, or <see cref="Absent"/> when the index holds no answer for the word.</param>
/// <param name="Surface">The word as PanGloss reads it, NFD and lower case; every span of every reading indexes it in UTF-16 code units.</param>
/// <param name="Readings">The readings in PanGloss's order, none dropped or merged.</param>
public sealed record RowParse(string State, string Surface, IReadOnlyList<WordReading> Readings)
{
    /// <summary>The state of a word the parse index holds no answer for.</summary>
    public const string Absent = "absent";

    /// <summary>False when the readings may be fewer than the grammar's: the parse was capped, timed out or failed, or there is no answer.</summary>
    public bool Complete => State != Absent && !ReadingStates.MayBeIncomplete(State);

    /// <summary>The surface of a word, as PanGloss reads it.</summary>
    public static string SurfaceOf(string word) => word.Normalize(NormalizationForm.FormD).ToLowerInvariant();

    /// <summary>Guessed roots refused because they matched a listed stem; null when off or none.</summary>
    public IReadOnlyList<string>? RefusedListedStemGuesses { get; init; }

    /// <summary>The parse of a word: its readings, or the absent state when the index has none.</summary>
    public static RowParse Of(string word, WordReadings? readings) =>
        new(readings?.State ?? Absent, SurfaceOf(word), readings?.Readings ?? [])
        {
            RefusedListedStemGuesses = readings?.RefusedListedStemGuesses is { Count: > 0 } refused ? refused : null,
        };
}

/// <summary>What a <c>+parse</c> read says once, for the answer's header rather than every row.</summary>
/// <param name="GlossWritingSystems">The analysis writing systems each sense's glosses are given in, in the order asked; the project's default when none was.</param>
/// <param name="ListedFormWritingSystem">The vernacular writing system <c>lexicon.listedForm</c> is read in; null when the project names none.</param>
/// <param name="LexiconFile">The lexicon file that was read.</param>
/// <param name="LexiconFromParseState">True when that file is the grammar state the parses came from, false when it is the project, which may have moved on since.</param>
public sealed record ParseInfo(IReadOnlyList<string> GlossWritingSystems, string? ListedFormWritingSystem, string? LexiconFile, bool LexiconFromParseState)
{
    /// <summary>The unit of every span: UTF-16 code units, the unit of a .NET string and a JavaScript one.</summary>
    public const string Offsets = "utf16";

    /// <summary>The form of the surface the spans index.</summary>
    public const string SurfaceForm = "NFD-lower";

    /// <summary><c>lexicon.state</c> when the lexicon is the grammar state's own file.</summary>
    public const string ParseStateName = "parse-state";

    /// <summary><c>lexicon.state</c> when the lexicon is the project, which may differ from the state the parses came from.</summary>
    public const string ProjectName = "project";

    /// <summary>The header block of an answer that carries <c>parse</c> objects.</summary>
    public JsonObject ToJson() => new()
    {
        ["offsets"] = Offsets,
        ["surfaceForm"] = SurfaceForm,
        ["glossWritingSystems"] = new JsonArray([.. GlossWritingSystems.Select(ws => (JsonNode?)ws)]),
        ["listedFormWritingSystem"] = ListedFormWritingSystem,
        ["lexicon"] = new JsonObject { ["file"] = LexiconFile is null ? null : Path.GetFileName(LexiconFile), ["state"] = LexiconFromParseState ? ParseStateName : ProjectName },
    };
}

/// <summary>Writes a row's <c>parse</c> object, the one JSON shape of a reading.</summary>
public static class ParseJson
{
    /// <summary>The <c>parse</c> object of a row: <c>state</c>, <c>complete</c>, <c>surface</c> and <c>readings</c>, each reading's glosses in <paramref name="glossWritingSystems"/>.</summary>
    public static JsonObject Of(RowParse parse, IReadOnlyList<string> glossWritingSystems)
    {
        var node = new JsonObject
        {
            ["state"] = parse.State,
            ["complete"] = parse.Complete,
            ["surface"] = parse.Surface,
            ["readings"] = new JsonArray([.. parse.Readings.Select(reading => (JsonNode?)Reading(reading, glossWritingSystems))]),
        };
        if (parse.RefusedListedStemGuesses is { Count: > 0 } refused)
            node["refusedListedStemGuesses"] = new JsonArray([.. refused.Select(stem => (JsonNode?)stem)]);
        return node;
    }

    private static JsonObject Reading(WordReading reading, IReadOnlyList<string> glossWritingSystems)
    {
        var node = new JsonObject
        {
            ["approved"] = reading.Approved,
            ["morphs"] = new JsonArray([.. reading.Morphs.Select(morph => (JsonNode?)Morph(morph, glossWritingSystems))]),
        };
        if (ShownMorphs.Adds(reading) && reading.Occurrences is { } occurrences)
            node["occurrences"] = new JsonArray([.. occurrences.Select(list => (JsonNode?)new JsonArray([.. list.Select(morph => (JsonNode?)Shown(morph))]))]);
        if (reading.Unattributed is { Count: > 0 } unowned)
            node["unattributed"] = new JsonArray([.. unowned.Select(run => (JsonNode?)new JsonObject { ["start"] = run.Start, ["end"] = run.End, ["reason"] = run.Reason })]);
        if (reading.SplitOfListedEntry is not null) node["splitOfListedEntry"] = Canonical(reading.SplitOfListedEntry);
        return node;
    }

    private static JsonObject Shown(ShownMorph morph)
    {
        var node = new JsonObject { ["allomorph"] = Canonical(morph.Allomorph), ["msa"] = Canonical(morph.Msa) };
        if (morph.InflType is not null) node["inflType"] = morph.InflType;
        if (morph.Guessed is not null) node["guessed"] = morph.Guessed;
        return node;
    }

    private static JsonObject Morph(ReadingMorph morph, IReadOnlyList<string> glossWritingSystems)
    {
        var node = new JsonObject { ["allomorph"] = Canonical(morph.Form), ["msa"] = Canonical(morph.Msa) };
        if (morph.InflType is not null) node["inflType"] = morph.InflType;
        if (!string.IsNullOrEmpty(morph.InflTypeName)) node["inflTypeName"] = morph.InflTypeName;
        if (!string.IsNullOrEmpty(morph.GlossAppend)) node["glossAppend"] = morph.GlossAppend;
        if (!string.IsNullOrEmpty(morph.InflTypeFeatures)) node["inflTypeFeatures"] = morph.InflTypeFeatures;
        if (morph.Slot is not null) node["slot"] = Canonical(morph.Slot);
        if (morph.GuessedString is not null) node["guessed"] = morph.GuessedString;
        switch (morph.Place)
        {
            case MorphPlace.Placed placed:
                node["text"] = morph.Text;
                node["spans"] = new JsonArray([.. placed.Spans.Select(span => (JsonNode?)new JsonObject { ["start"] = span.Start, ["end"] = span.End })]);
                break;
            case MorphPlace.Unplaced unplaced:
                node["text"] = null;
                node["spans"] = null;
                node["spanReason"] = unplaced.Reason;
                break;
        }
        if (morph.Lexicon is { } lexicon) node["lexicon"] = Lexicon(lexicon, morph.ListedForm, glossWritingSystems);
        return node;
    }

    private static JsonObject Lexicon(MorphLexicon lexicon, string? listedForm, IReadOnlyList<string> glossWritingSystems)
    {
        if (!lexicon.Found) return new JsonObject { ["status"] = "not-found", ["listedForm"] = listedForm };
        var node = new JsonObject { ["status"] = "found", ["entry"] = Canonical(lexicon.Entry), ["headword"] = lexicon.Headword, ["kind"] = lexicon.Kind };
        if (lexicon.MorphType is not null) node["morphType"] = lexicon.MorphType;
        if (lexicon.Category is not null) node["category"] = lexicon.Category;
        if (lexicon.FromCategory is not null) node["fromCategory"] = lexicon.FromCategory;
        if (lexicon.ToCategory is not null) node["toCategory"] = lexicon.ToCategory;
        node["listedForm"] = listedForm;
        node["senses"] = new JsonArray([.. (lexicon.Senses ?? []).Select(sense =>
        {
            var glosses = new JsonObject();
            foreach (var ws in glossWritingSystems) glosses[ws] = sense.GlossIn(ws);
            var shown = new JsonObject { ["id"] = Canonical(sense.Id) };
            if (sense.Outline is not null) shown["outline"] = sense.Outline;
            shown["glosses"] = glosses;
            return (JsonNode?)shown;
        })]);
        return node;
    }

    /// <summary>Writes the <c>parse</c> object of a row directly to <paramref name="writer"/> with no intermediate <see cref="JsonNode"/> allocations.</summary>
    public static void Write(Utf8JsonWriter writer, RowParse parse, IReadOnlyList<string> glossWritingSystems)
    {
        writer.WriteStartObject();
        writer.WriteString("state", parse.State);
        writer.WriteBoolean("complete", parse.Complete);
        writer.WriteString("surface", parse.Surface);
        writer.WriteStartArray("readings");
        foreach (var reading in parse.Readings) WriteReading(writer, reading, glossWritingSystems);
        writer.WriteEndArray();
        if (parse.RefusedListedStemGuesses is { Count: > 0 } refused)
        {
            writer.WriteStartArray("refusedListedStemGuesses");
            foreach (var stem in refused) writer.WriteStringValue(stem);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WriteReading(Utf8JsonWriter writer, WordReading reading, IReadOnlyList<string> glossWritingSystems)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("approved", reading.Approved);
        writer.WriteStartArray("morphs");
        foreach (var morph in reading.Morphs) WriteMorph(writer, morph, glossWritingSystems);
        writer.WriteEndArray();
        if (ShownMorphs.Adds(reading) && reading.Occurrences is { } occurrences)
        {
            writer.WriteStartArray("occurrences");
            foreach (var list in occurrences)
            {
                writer.WriteStartArray();
                foreach (var morph in list) WriteShown(writer, morph);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        if (reading.Unattributed is { Count: > 0 } unowned)
        {
            writer.WriteStartArray("unattributed");
            foreach (var run in unowned)
            {
                writer.WriteStartObject();
                writer.WriteNumber("start", run.Start);
                writer.WriteNumber("end", run.End);
                writer.WriteString("reason", run.Reason);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        if (reading.SplitOfListedEntry is not null) writer.WriteString("splitOfListedEntry", Canonical(reading.SplitOfListedEntry));
        writer.WriteEndObject();
    }

    private static void WriteShown(Utf8JsonWriter writer, ShownMorph morph)
    {
        writer.WriteStartObject();
        writer.WriteString("allomorph", Canonical(morph.Allomorph));
        writer.WriteString("msa", Canonical(morph.Msa));
        if (morph.InflType is not null) writer.WriteString("inflType", morph.InflType);
        if (morph.Guessed is not null) writer.WriteString("guessed", morph.Guessed);
        writer.WriteEndObject();
    }

    private static void WriteMorph(Utf8JsonWriter writer, ReadingMorph morph, IReadOnlyList<string> glossWritingSystems)
    {
        writer.WriteStartObject();
        writer.WriteString("allomorph", Canonical(morph.Form));
        writer.WriteString("msa", Canonical(morph.Msa));
        if (morph.InflType is not null) writer.WriteString("inflType", morph.InflType);
        if (!string.IsNullOrEmpty(morph.InflTypeName)) writer.WriteString("inflTypeName", morph.InflTypeName);
        if (!string.IsNullOrEmpty(morph.GlossAppend)) writer.WriteString("glossAppend", morph.GlossAppend);
        if (!string.IsNullOrEmpty(morph.InflTypeFeatures)) writer.WriteString("inflTypeFeatures", morph.InflTypeFeatures);
        if (morph.Slot is not null) writer.WriteString("slot", Canonical(morph.Slot));
        if (morph.GuessedString is not null) writer.WriteString("guessed", morph.GuessedString);
        switch (morph.Place)
        {
            case MorphPlace.Placed placed:
                writer.WriteString("text", morph.Text);
                writer.WriteStartArray("spans");
                foreach (var span in placed.Spans)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("start", span.Start);
                    writer.WriteNumber("end", span.End);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                break;
            case MorphPlace.Unplaced unplaced:
                writer.WriteNull("text");
                writer.WriteNull("spans");
                writer.WriteString("spanReason", unplaced.Reason);
                break;
        }
        if (morph.Lexicon is { } lexicon)
        {
            writer.WritePropertyName("lexicon");
            WriteLexicon(writer, lexicon, morph.ListedForm, glossWritingSystems);
        }
        writer.WriteEndObject();
    }

    private static void WriteLexicon(Utf8JsonWriter writer, MorphLexicon lexicon, string? listedForm, IReadOnlyList<string> glossWritingSystems)
    {
        writer.WriteStartObject();
        if (!lexicon.Found)
        {
            writer.WriteString("status", "not-found");
            writer.WriteString("listedForm", listedForm);
            writer.WriteEndObject();
            return;
        }
        writer.WriteString("status", "found");
        writer.WriteString("entry", Canonical(lexicon.Entry));
        writer.WriteString("headword", lexicon.Headword);
        writer.WriteString("kind", lexicon.Kind);
        if (lexicon.MorphType is not null) writer.WriteString("morphType", lexicon.MorphType);
        if (lexicon.Category is not null) writer.WriteString("category", lexicon.Category);
        if (lexicon.FromCategory is not null) writer.WriteString("fromCategory", lexicon.FromCategory);
        if (lexicon.ToCategory is not null) writer.WriteString("toCategory", lexicon.ToCategory);
        writer.WriteString("listedForm", listedForm);
        writer.WriteStartArray("senses");
        if (lexicon.Senses is { Count: > 0 } senses)
        {
            foreach (var sense in senses)
            {
                writer.WriteStartObject();
                writer.WriteString("id", Canonical(sense.Id));
                if (sense.Outline is not null) writer.WriteString("outline", sense.Outline);
                writer.WriteStartObject("glosses");
                foreach (var ws in glossWritingSystems) writer.WriteString(ws, sense.GlossIn(ws));
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static string? Canonical(string? id) => Guid.TryParse(id, out var guid) ? CanonicalId.FromGuid(guid).Value : id;
}
