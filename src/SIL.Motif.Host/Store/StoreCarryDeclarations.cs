using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Host.Store;

/// <summary>
/// Writes what a person declared on the past Trials of each open Proposal onto that Proposal as a Motif note: the
/// upgrade drops the Trials and reports that hold those lists, and no later run can measure them again. Nothing
/// written here is read back as a declaration.
/// </summary>
internal static class StoreCarryDeclarations
{
    private static readonly (string Input, string Kind)[] StartLists =
    [
        ("expectedLosses", TrialDeclarationKinds.Loss),
        ("expectedGoldDoubled", TrialDeclarationKinds.GoldDoubled),
        ("expectedCapped", TrialDeclarationKinds.ExpectedCapped),
        ("expectedGain", Gain),
        ("expectedOpen", TrialDeclarationKinds.Open),
        ("expectedWork", TrialDeclarationKinds.ExpectedWork),
        ("expectedLostReadings", TrialDeclarationKinds.LostReading),
        ("expectedSplitListed", TrialDeclarationKinds.ExpectedSplitListed),
    ];

    private const string Gain = "gain";
    private const string AtStart = "Given when the Trial started";

    /// <summary>The most lines of one kind that a note lists; it says how many more there were.</summary>
    internal const int MaxLinesPerKind = 500;

    private static readonly string OpenProposals =
        "SELECT ProposalId FROM main.Proposals WHERE " + MotifSchema.OpenProposalSql;

    private sealed class Declared
    {
        public SortedSet<string> How { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Trials { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Note
    {
        public Dictionary<string, Dictionary<string, Declared>> Kinds { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Partial { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

        public void Add(string kind, IEnumerable<string>? lines, string how, string trial)
        {
            foreach (var line in lines ?? [])
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!Kinds.TryGetValue(kind, out var declared))
                    Kinds[kind] = declared = new(StringComparer.Ordinal);
                if (!declared.TryGetValue(line, out var entry)) declared[line] = entry = new();
                entry.How.Add(how);
                entry.Trials.Add(trial);
            }
        }
    }

    private sealed class Carry
    {
        public SortedDictionary<string, Note> Notes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> TrialDates { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReadTrials { get; } = new(StringComparer.Ordinal);
        public HashSet<string> UnreadableTrials { get; } = new(StringComparer.Ordinal);

        public Note For(string proposal) =>
            Notes.TryGetValue(proposal, out var note) ? note : Notes[proposal] = new();

        public void Unreadable(string? proposal, string job, string date)
        {
            UnreadableTrials.Add(job);
            if (proposal is not null) For(proposal).Unreadable.Add($"{date} (job {job})");
        }
    }

    /// <summary>
    /// Adds the notes to <paramref name="target"/>, which holds the carried Proposals and has the older store attached
    /// as <c>old</c>. A Proposal that already has the same note is left as it is. Returns how many Trials' declarations
    /// could not be read.
    /// </summary>
    internal static int Write(SqliteConnection target)
    {
        var carry = new Carry();
        ReadStartLists(target, carry);
        ReadReports(target, carry);
        foreach (var (proposal, note) in carry.Notes)
            Insert(target, proposal, Compose(note));
        return carry.UnreadableTrials.Count;
    }

    // SQLite takes each list out of the input, which can outgrow the whole memory budget.
    private static void ReadStartLists(SqliteConnection target, Carry carry)
    {
        var jobs = Columns(target, "Jobs");
        if (!jobs.Contains("Kind")) return;
        var split = Columns(target, "JobPayloads").Contains("InputJson");
        var input = split ? "p.InputJson" : "j.InputJson";
        var from = "old.Jobs AS j" + (split ? " LEFT JOIN old.JobPayloads AS p ON p.JobId = j.JobId" : "");
        var queued = $"CASE WHEN json_valid({input}) THEN json_extract({input}, '$.proposalJson') END";
        var fromInput = $"CASE WHEN json_valid({queued}) THEN json_extract({queued}, '$.proposalId') END";
        var proposalOf = jobs.Contains("TrialProposalId") ? $"COALESCE(j.TrialProposalId, {fromInput})" : fromInput;

        var trials = new List<(string Job, string? Proposal, string Date)>();
        using (var command = target.CreateCommand())
        {
            // Materialized so that a large input is parsed once for its Proposal, not once for each use of it.
            command.CommandText = $"""
                WITH trials AS MATERIALIZED (SELECT j.JobId, {proposalOf} AS Proposal, j.CreatedUtc,
                    {input} IS NOT NULL AND NOT json_valid({input}) AS Broken FROM {from} WHERE j.Kind = 'trial')
                SELECT JobId, Proposal, CreatedUtc FROM trials
                WHERE Proposal IN ({OpenProposals}) OR (Proposal IS NULL AND Broken)
                ORDER BY CreatedUtc, JobId;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                trials.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    Date(reader.GetString(2))));
        }

        var paths = string.Join(", ", StartLists.Select(list => $"'$.{list.Input}'"));
        using var lists = target.CreateCommand();
        lists.CommandText = $"""
            SELECT {input} IS NULL, CASE WHEN json_valid({input}) THEN json_extract({input}, {paths}) END
            FROM {from} WHERE j.JobId = $job;
            """;
        var id = lists.Parameters.Add("$job", SqliteType.Text);
        foreach (var (job, proposal, date) in trials)
        {
            carry.TrialDates[job] = date;
            id.Value = job;
            using var reader = lists.ExecuteReader();
            // An input that is gone is recovered from the Trial's reports, like a purged job.
            if (!reader.Read() || reader.GetInt64(0) != 0) continue;
            if (reader.IsDBNull(1)) { carry.Unreadable(proposal, job, date); continue; }
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(1));
                var read = StartLists.Select((list, index) => (list.Kind, Lines: list.Kind is TrialDeclarationKinds.ExpectedWork or TrialDeclarationKinds.ExpectedSplitListed
                        ? Reason(document.RootElement[index]) : Strings(document.RootElement[index])))
                    .ToArray();
                if (proposal is not null)
                    foreach (var (kind, lines) in read)
                        if (lines.Count > 0) carry.For(proposal).Add(kind, lines, AtStart, date);
                carry.ReadTrials.Add(job);
            }
            catch (Exception exception) when (IsUnreadable(exception)) { carry.Unreadable(proposal, job, date); }
        }
    }

    // Newest first: only a later loss list takes back an older report's own after-Trial losses.
    private static void ReadReports(SqliteConnection target, Carry carry)
    {
        if (!Columns(target, "ReviewReports").Contains("TrialJobId")) return;
        const string summary = "CASE WHEN json_valid(SummaryJson) THEN SummaryJson END";
        using var command = target.CreateCommand();
        command.CommandText = $"""
            SELECT TrialJobId, ProposalId, MIN(CreatedUtc) OVER (PARTITION BY TrialJobId),
                CASE WHEN json_valid(SummaryJson) THEN json_extract(SummaryJson, '$.laterDeclarations',
                    '$.lossDeclarations', '$.gate.expectedLosses', '$.expectedCappedWords', '$.heldWaivedWords',
                    '$.gainTargets', '$.openWaivedWords', '$.expectedWorkReason', '$.unusedWorkReason', '$.losses.lostGoldReadings', '$.expectedSplitListedReason', '$.unusedSplitListedReason') END
            FROM old.ReviewReports WHERE ProposalId IN ({OpenProposals})
            ORDER BY TrialJobId, COALESCE(json_extract({summary}, '$.judgedUtc'), CreatedUtc) DESC, ReportId DESC;
            """;
        using var reader = command.ExecuteReader();
        string? last = null;
        var replaced = false;
        var readable = false;
        var listed = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var job = reader.GetString(0);
            var newest = job != last;
            if (newest)
            {
                replaced = readable = false;
                listed.Clear();
            }
            last = job;
            var proposal = reader.GetString(1);
            var date = carry.TrialDates.TryGetValue(job, out var queued) ? queued : Date(reader.GetString(2));
            var found = !carry.ReadTrials.Contains(job);
            // A job that is gone leaves only its reports, and they never hold every list it started with.
            if (found && !carry.UnreadableTrials.Contains(job)) carry.For(proposal).Partial.Add(date);
            try
            {
                if (reader.IsDBNull(3)) throw new JsonException("The report summary is not JSON.");
                using var document = JsonDocument.Parse(reader.GetString(3));
                var root = document.RootElement;
                var later = root[0].ValueKind == JsonValueKind.Null ? null
                    : root[0].Deserialize<IReadOnlyList<TrialLaterDeclaration>>(ReviewJson.Options);
                var losses = root[1].ValueKind == JsonValueKind.Null ? null
                    : root[1].Deserialize<TrialLossDeclarations>(ReviewJson.Options);
                // Why a list is carried although a newer report of the Trial exists.
                var passedOver = newest ? ""
                    : readable ? "; a newer report of this Trial does not list it"
                    : "; a newer report of this Trial could not be read";
                if (later is not null && !readable)
                    foreach (var item in later)
                        carry.For(proposal).Add(item.Kind, item.Lines,
                            $"Declared later by {item.DeclaredBy} on {Date(item.DeclaredUtc)}{passedOver}", date);
                if (later is null && !replaced && losses is not null)
                    foreach (var line in losses.AfterTrial)
                        carry.For(proposal).Add(TrialDeclarationKinds.Loss, [line],
                            $"Declared later on {Date(losses.DeclaredUtc)}{(listed.Contains(line) ? "" : passedOver)}", date);
                if (found) AddStartLists(carry.For(proposal), root, later, losses, date);
                replaced |= later?.Any(item => item.Kind == TrialDeclarationKinds.Loss) == true;
                listed.UnionWith(losses?.AfterTrial ?? []);
                readable = true;
            }
            catch (Exception exception) when (IsUnreadable(exception))
            {
                carry.Unreadable(proposal, job, date);
            }
        }
    }

    // A report also counts words declared later, which the Trial did not start with.
    private static void AddStartLists(Note note, JsonElement root, IReadOnlyList<TrialLaterDeclaration>? later,
        TrialLossDeclarations? losses, string date)
    {
        IEnumerable<string> Since(string kind) =>
            (later ?? []).Where(item => item.Kind == kind).SelectMany(item => item.Lines);
        void Add(string kind, IEnumerable<string> lines, IEnumerable<string> declaredLater)
        {
            var words = declaredLater.Select(Word).ToHashSet(StringComparer.Ordinal);
            note.Add(kind, lines.Where(line => !words.Contains(Word(line))), AtStart, date);
        }

        var lossesLater = Since(TrialDeclarationKinds.Loss).Concat(losses?.AfterTrial ?? []).ToArray();
        note.Add(TrialDeclarationKinds.Loss, losses?.StartTime, AtStart, date);
        Add(TrialDeclarationKinds.Loss, Strings(root[2]), lossesLater);
        Add(TrialDeclarationKinds.ExpectedCapped, Strings(root[3]).Select(line => line.Split('\t', 2)[0]),
            Since(TrialDeclarationKinds.ExpectedCapped));
        Add(TrialDeclarationKinds.GoldDoubled, Strings(root[4]), Since(TrialDeclarationKinds.GoldDoubled));
        Add(TrialDeclarationKinds.Open, Strings(root[6]), Since(TrialDeclarationKinds.Open));
        Add(TrialDeclarationKinds.ExpectedWork, Reason(root[7]).Concat(Reason(root[8])), Since(TrialDeclarationKinds.ExpectedWork));
        Add(TrialDeclarationKinds.ExpectedSplitListed, Reason(root[10]).Concat(Reason(root[11])), Since(TrialDeclarationKinds.ExpectedSplitListed));
        if (root[9].ValueKind != JsonValueKind.Null)
            Add(TrialDeclarationKinds.LostReading, root[9].Deserialize<IReadOnlyList<TrialLostCause>>(ReviewJson.Options)!
                .Where(group => group.Reason is not null).Select(group => group.DeclarationLine(group.Reason!)),
                Since(TrialDeclarationKinds.LostReading));
        if (root[5].ValueKind != JsonValueKind.Null)
            note.Add(Gain, root[5].Deserialize<IReadOnlyList<GainTarget>>(ReviewJson.Options)!
                .Select(target => target.Word), AtStart, date);
    }

    private static IReadOnlyList<string> Strings(JsonElement list)
    {
        if (list.ValueKind == JsonValueKind.Null) return [];
        var lines = list.Deserialize<IReadOnlyList<string>>()!;
        return lines.All(line => line is not null) ? lines : throw new JsonException("A declared line is null.");
    }

    // A reason is stored as one string, not as a list.
    private static IReadOnlyList<string> Reason(JsonElement reason) => reason.ValueKind == JsonValueKind.Null ? []
        : [reason.GetString()!];

    private static bool IsUnreadable(Exception exception) =>
        exception is JsonException or InvalidOperationException or KeyNotFoundException;

    private static string Word(string line) =>
        line.Split('\t', 2)[0].Trim().Normalize(NormalizationForm.FormC);

    private static string Name(string kind) => kind switch
    {
        TrialDeclarationKinds.Loss => "Expected losses (--expect-loss)",
        TrialDeclarationKinds.GoldDoubled => "Expected second readings (--expect-gold-doubled)",
        TrialDeclarationKinds.ExpectedCapped => "Words expected to stop on a parser budget (--expect-capped)",
        Gain => "Expected gains (--expect-gain)",
        TrialDeclarationKinds.Open => "Words meant to stay without a reading (--expect-open)",
        TrialDeclarationKinds.ExpectedWork => "Why parser work was meant to rise (--expect-work)",
        TrialDeclarationKinds.LostReading => "Causes of lost readings meant to happen (--expect-lost-reading)",
        TrialDeclarationKinds.ExpectedSplitListed => "Why new second readings that split a listed word were accepted (--expect-split-listed)",
        _ => kind,
    };

    private static string Date(string utc) =>
        DateTimeOffset.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : utc;

    private static string Few(SortedSet<string> items, string between) => items.Count <= 4
        ? string.Join(between, items)
        : string.Join(between, items.Take(3)) + $" and {items.Count - 3} more, the last {items.Max}";

    private static string Trials(SortedSet<string> dates) =>
        (dates.Count == 1 ? "Trial of " : "Trials of ") + Few(dates, ", ");

    // Each line is listed once, under how and on which Trials it was declared.
    private static string Compose(Note note)
    {
        var text = new StringBuilder("**Declared on past Trials of this Proposal**\n\n")
            .Append("A Motif store upgrade deleted those Trials. Nothing here is applied again: declare what still ")
            .Append("holds on the next Trial.\n");
        if (note.Partial.Count > 0)
            text.Append("\nThe start-time lists of the ").Append(Trials(note.Partial))
                .Append(" could not be recovered in full. The backup made by this upgrade has them if the old store did.\n");
        if (note.Unreadable.Count > 0)
            text.Append("\nThe declarations of the ").Append(Trials(note.Unreadable))
                .Append(" could not be read. The backup made by this upgrade keeps the old store.\n");
        foreach (var (kind, declared) in note.Kinds.OrderBy(pair => Name(pair.Key), StringComparer.Ordinal))
        {
            text.Append("\n### ").Append(Name(kind)).Append('\n');
            var groups = declared
                .GroupBy(pair => Few(pair.Value.How, "; ") + ". " + Trials(pair.Value.Trials) + ".", StringComparer.Ordinal)
                .OrderByDescending(group => group.Max(pair => pair.Value.Trials.Max), StringComparer.Ordinal)
                .ThenBy(group => group.Key, StringComparer.Ordinal);
            var room = MaxLinesPerKind;
            foreach (var group in groups)
            {
                if (room == 0) break;
                var lines = group.Select(pair => pair.Key).Order(StringComparer.Ordinal).Take(room).ToArray();
                room -= lines.Length;
                // A fence longer than any run of backticks keeps each line as it was typed.
                var fence = "```";
                while (lines.Any(line => line.Contains(fence, StringComparison.Ordinal))) fence += "`";
                text.Append('\n').Append(group.Key).Append("\n\n").Append(fence).Append('\n');
                foreach (var line in lines) text.Append(line).Append('\n');
                text.Append(fence).Append('\n');
            }
            if (declared.Count > MaxLinesPerKind)
                text.Append('\n').Append((declared.Count - MaxLinesPerKind).ToString(CultureInfo.InvariantCulture))
                    .Append(" more lines of this kind are left out of this note. The backup made by this upgrade has them.\n");
        }
        return text.ToString();
    }

    private static void Insert(SqliteConnection target, string proposal, string text)
    {
        using var insert = target.CreateCommand();
        insert.CommandText = $"""
            INSERT INTO main.ProposalComments
                (ProposalId, Kind, AuthorLabel, PersonName, Text, IntentDigest, CreatedUtc)
            SELECT ProposalId, 'system', $author, '', $text, CurrentIntentDigest, $created FROM main.Proposals
            WHERE ProposalId = $id AND {MotifSchema.OpenProposalSql} AND NOT EXISTS
                (SELECT 1 FROM main.ProposalComments AS c
                 WHERE c.ProposalId = $id AND c.Kind = 'system' AND c.Text = $text);
            """;
        insert.Parameters.AddWithValue("$id", proposal);
        insert.Parameters.AddWithValue("$author", MotifSchema.SystemAuthorLabel);
        insert.Parameters.AddWithValue("$text", text);
        insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        insert.ExecuteNonQuery();
    }

    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table, 'old');";
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) columns.Add(reader.GetString(0));
        return columns;
    }
}
