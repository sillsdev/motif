using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Host.Store;

/// <summary>
/// An upgrade deletes past Trials, so what a person declared on them for an open Proposal is written onto that Proposal
/// as a Motif note. Nothing is declared again: the note is for the person to read and repeat.
/// </summary>
internal static class StoreCarryDeclarations
{
    // Each list: its Trial input property and its kind.
    private static readonly (string Property, string Kind)[] StartLists =
        [("expectedLosses", TrialDeclarationKinds.Loss), ("expectedGoldDoubled", TrialDeclarationKinds.GoldDoubled),
            ("expectedCapped", TrialDeclarationKinds.ExpectedCapped), ("expectedGain", Gain)];

    // A gain can only be declared when a Trial starts.
    private const string Gain = "gain";
    private const string AtStart = "given when the Trial started";

    private sealed class Section(string heading, IReadOnlyList<string> lines)
    {
        public string Heading { get; } = heading;
        public IReadOnlyList<string> Lines { get; } = lines;
        public List<string> Trials { get; } = [];
    }

    /// <summary>
    /// Writes one note on each open Proposal of <paramref name="target"/> whose Trials in the attached <c>old</c> store
    /// carry declarations: the lists given when a Trial started, and the lists declared later on its review page. Only
    /// the declaration lists reach managed memory, because a Trial's input can outgrow the memory budget.
    /// </summary>
    internal static void Write(SqliteConnection target)
    {
        var notes = new SortedDictionary<string, Dictionary<string, Section>>(StringComparer.Ordinal);
        var trialDates = new Dictionary<string, string>(StringComparer.Ordinal);
        ReadStartLists(target, notes, trialDates);
        ReadLaterLists(target, notes, trialDates);
        foreach (var (proposalId, sections) in notes) Insert(target, proposalId, Compose(sections.Values));
    }

    private static void ReadStartLists(SqliteConnection target, IDictionary<string, Dictionary<string, Section>> notes,
        IDictionary<string, string> trialDates)
    {
        var jobs = Columns(target, "Jobs");
        if (!jobs.Contains("Kind")) return;
        var separate = Columns(target, "JobPayloads").Contains("InputJson");
        if (!separate && !jobs.Contains("InputJson")) return;
        var input = separate ? "p.InputJson" : "j.InputJson";
        var proposal = jobs.Contains("TrialProposalId")
            ? "j.TrialProposalId"
            : $"json_extract(json_extract({input}, '$.proposalJson'), '$.proposalId')";
        var paths = string.Join(", ", StartLists.Select(list => $"'$.{list.Property}'"));

        using var command = target.CreateCommand();
        command.CommandText = $"""
            SELECT j.JobId, j.CreatedUtc, {proposal}, json_extract({input}, {paths})
            FROM old.Jobs j {(separate ? "JOIN old.JobPayloads p ON p.JobId = j.JobId" : "")}
            WHERE j.Kind = 'trial' ORDER BY j.CreatedUtc, j.JobId;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var date = Date(reader.GetString(1));
            trialDates[reader.GetString(0)] = date;
            if (reader.IsDBNull(2)) continue;
            using var lists = JsonDocument.Parse(reader.GetString(3));
            for (var i = 0; i < StartLists.Length; i++)
                Add(notes, reader.GetString(2), StartLists[i].Kind, AtStart, lists.RootElement[i], date);
        }
    }

    private static void ReadLaterLists(SqliteConnection target, IDictionary<string, Dictionary<string, Section>> notes,
        IReadOnlyDictionary<string, string> trialDates)
    {
        if (!Columns(target, "ReviewReports").Contains("SummaryJson")) return;
        using var command = target.CreateCommand();
        // A Trial's newest report holds every later declaration still in force; an older one holds replaced lists.
        command.CommandText = """
            SELECT TrialJobId, CreatedUtc, ProposalId, json_extract(SummaryJson, '$.laterDeclarations'),
                json_extract(SummaryJson, '$.lossDeclarations.startTime')
            FROM old.ReviewReports
            ORDER BY TrialJobId, COALESCE(json_extract(SummaryJson, '$.judgedUtc'), CreatedUtc) DESC, ReportId DESC;
            """;
        using var reader = command.ExecuteReader();
        string? previous = null;
        while (reader.Read())
        {
            var job = reader.GetString(0);
            if (job == previous) continue;
            previous = job;
            if (reader.IsDBNull(3)) continue;
            using var declarations = JsonDocument.Parse(reader.GetString(3));
            if (!trialDates.TryGetValue(job, out var date))
            {
                // The report outlived its Trial job, so its own copy of the start-time losses is the only one.
                date = Date(reader.GetString(1));
                if (!reader.IsDBNull(4))
                {
                    using var start = JsonDocument.Parse(reader.GetString(4));
                    Add(notes, reader.GetString(2), TrialDeclarationKinds.Loss, AtStart, start.RootElement, date);
                }
            }
            foreach (var declaration in declarations.RootElement.EnumerateArray())
                Add(notes, reader.GetString(2), declaration.GetProperty("kind").GetString()!,
                    $"declared after the Trial by {declaration.GetProperty("declaredBy").GetString()} on " +
                    Date(declaration.GetProperty("declaredUtc").GetString()!),
                    declaration.GetProperty("lines"), date);
        }
    }

    private static void Add(IDictionary<string, Dictionary<string, Section>> notes, string proposalId, string kind,
        string when, JsonElement list, string trialDate)
    {
        if (list.ValueKind != JsonValueKind.Array) return;
        var lines = list.EnumerateArray().Select(line => line.GetString() ?? "").Where(line => line.Trim().Length > 0).ToArray();
        if (lines.Length == 0) return;
        var heading = $"{Name(kind)}, {when}";
        if (!notes.TryGetValue(proposalId, out var sections)) notes[proposalId] = sections = new(StringComparer.Ordinal);
        var key = heading + "\n" + string.Join("\n", lines);
        if (!sections.TryGetValue(key, out var section)) sections[key] = section = new(heading, lines);
        section.Trials.Add(trialDate);
    }

    private static string Name(string kind) => kind switch
    {
        TrialDeclarationKinds.Loss => "Expected losses (--expect-loss)",
        TrialDeclarationKinds.GoldDoubled => "Expected second readings (--expect-gold-doubled)",
        TrialDeclarationKinds.ExpectedCapped => "Words expected to stop on a parser budget (--expect-capped)",
        Gain => "Expected gains (--expect-gain)",
        _ => kind,
    };

    private static string Compose(IEnumerable<Section> sections)
    {
        var text = new StringBuilder("**Declared on past Trials of this Proposal**\n\n")
            .Append("A Motif store upgrade deleted those Trials. Nothing here is applied again: declare what still holds " +
                "on the next Trial.\n");
        foreach (var section in sections)
        {
            text.Append('\n').Append(section.Heading).Append(". Trial of ")
                .Append(string.Join(", ", section.Trials.Distinct(StringComparer.Ordinal))).Append(".\n\n```\n");
            foreach (var line in section.Lines) text.Append(line).Append('\n');
            text.Append("```\n");
        }
        return text.ToString();
    }

    // The join keeps the note to a Proposal that is still open; a decided one's discussion is frozen.
    private static void Insert(SqliteConnection target, string proposalId, string text)
    {
        using var insert = target.CreateCommand();
        insert.CommandText = $"""
            INSERT INTO main.ProposalComments (ProposalId, Kind, AuthorLabel, PersonName, Text, IntentDigest, CreatedUtc)
            SELECT ProposalId, 'system', $label, '', $text, CurrentIntentDigest, $now
            FROM main.Proposals WHERE ProposalId = $id AND {MotifSchema.OpenProposalSql}
                AND NOT EXISTS (SELECT 1 FROM main.ProposalComments WHERE ProposalId = $id AND Kind = 'system' AND Text = $text);
            """;
        insert.Parameters.AddWithValue("$label", MotifSchema.SystemAuthorLabel);
        insert.Parameters.AddWithValue("$text", text);
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        insert.Parameters.AddWithValue("$id", proposalId);
        insert.ExecuteNonQuery();
    }

    private static string Date(string utc) => utc.Length >= 10 ? utc[..10] : utc;

    private static HashSet<string> Columns(SqliteConnection target, string table)
    {
        using var command = target.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table, 'old');";
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }
}
