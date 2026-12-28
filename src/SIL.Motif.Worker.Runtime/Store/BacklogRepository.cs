using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>How a closed Backlog item was closed by hand; Done by a linked Proposal is read off that Proposal and never stored.</summary>
public static class BacklogClosures
{
    /// <summary>The work is done, closed by hand.</summary>
    public const string Done = "done";

    /// <summary>A question was answered.</summary>
    public const string Answered = "answered";

    /// <summary>The item was dropped, with a reason.</summary>
    public const string Dropped = "dropped";
}

/// <summary>The kinds of link a Backlog item holds.</summary>
public static class BacklogLinkKinds
{
    /// <summary>The item cannot proceed until the referenced item closes or the external reference is cleared.</summary>
    public const string BlockedBy = "blocked-by";

    /// <summary>The item was found while working on the referenced item or Proposal.</summary>
    public const string FoundDuring = "found-during";

    /// <summary>The item continues the referenced item.</summary>
    public const string FollowUpOf = "follow-up-of";

    /// <summary>Held by a Proposal, whose reference is the item it resolves; the item is Done when the Proposal is applied.</summary>
    public const string Resolves = "resolves";

    /// <summary>A Grammar Guide section, section number, the item cites.</summary>
    public const string Guide = "guide";

    /// <summary>A role has to decide; the reference is the role and the text is the question. It never blocks.</summary>
    public const string NeedsDecision = "needs-decision";

    /// <summary>Every kind.</summary>
    public static IReadOnlyList<string> All { get; } = [BlockedBy, FoundDuring, FollowUpOf, Resolves, Guide, NeedsDecision];
}

/// <summary>A target word an item names, with the effect the change should have on it.</summary>
/// <param name="Form">The word form.</param>
/// <param name="Effect"><c>gain</c>, <c>change</c> or <c>lose</c>, or null.</param>
public sealed record BacklogWord(string Form, string? Effect);

/// <summary>One Backlog item row.</summary>
public sealed record BacklogItemRow(
    string ItemId, int Seq, string Title, string? Intent, string? Scope, string? WordSet, IReadOnlyList<BacklogWord> Words,
    string? Effect, int? Rung, IReadOnlyList<int> RungTried, IReadOnlyList<string> Cites, bool IsQuestion, string? ParentId,
    int Position, string CreatedBy, string? CreatedSession, string CreatedUtc, string UpdatedBy, string UpdatedUtc,
    string? ClosedKind, string? ClosedText, string? ClosedGuide, string? ClosedRefKind, string? ClosedRef, string? ClosedBy,
    string? ClosedUtc);

/// <summary>One link row; a needs-decision link keeps its row, cleared, with the answer.</summary>
public sealed record BacklogLinkRow(
    long LinkId, string OwnerId, string Kind, string Ref, string? Text, string CreatedBy, string CreatedUtc, string? ClearedUtc,
    string? Answer);

/// <summary>
/// The Backlog of one store: items, labels and links. It is authored workflow data, so a store upgrade keeps it (ADR 0047).
/// This class only reads and writes rows; the rules about what may be recorded when live in <c>BacklogCommands</c>.
/// </summary>
public sealed class BacklogRepository
{
    private readonly MotifDatabase _database;
    private readonly TimeProvider _clock;

    /// <summary>Opens the Backlog of one store.</summary>
    public BacklogRepository(MotifDatabase database, TimeProvider? clock = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _clock = clock ?? TimeProvider.System;
    }

    private const string Columns =
        "ItemId, Seq, Title, Intent, Scope, WordSet, WordsJson, Effect, Rung, RungTriedJson, CitesJson, IsQuestion, ParentId, " +
        "Position, CreatedBy, CreatedSession, CreatedUtc, UpdatedBy, UpdatedUtc, ClosedKind, ClosedText, ClosedGuide, " +
        "ClosedRefKind, ClosedRef, ClosedBy, ClosedUtc";

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>The fields a new item is born with.</summary>
    public sealed record NewItem(
        string Title, string? Intent, string? Scope, string? WordSet, IReadOnlyList<BacklogWord> Words, string? Effect, int? Rung,
        bool IsQuestion, string? ParentId, int? At, string CreatedBy, string? Session, IReadOnlyList<string>? Cites = null,
        IReadOnlyList<int>? RungTried = null);

    /// <summary>The fields an edit changes; a null leaves the field, and <see cref="ClearParent"/> makes the item a root.</summary>
    public sealed record ItemEdit(
        string? Title = null, string? Intent = null, string? Scope = null, int? Rung = null, string? ParentId = null,
        bool ClearParent = false, int? At = null, IReadOnlyList<int>? RungTried = null);

    /// <summary>Stores a new item under the next permanent <c>BI-n</c> id; an id is never reused, because no item is ever deleted.</summary>
    public BacklogItemRow Add(NewItem item)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var seq = Convert.ToInt32(Scalar(connection, transaction, "SELECT COALESCE(MAX(Seq), 0) + 1 FROM BacklogItems;"),
            CultureInfo.InvariantCulture);
        var id = "BI-" + seq.ToString(CultureInfo.InvariantCulture);
        var position = Place(connection, transaction, item.ParentId, item.At, null);
        var now = Now();
        Insert(connection, transaction, new BacklogItemRow(id, seq, item.Title, item.Intent, item.Scope, item.WordSet, item.Words,
            item.Effect, item.Rung, item.RungTried ?? [], item.Cites ?? [], item.IsQuestion, item.ParentId, position, item.CreatedBy, item.Session,
            now, item.CreatedBy, now, null, null, null, null, null, null, null));
        transaction.Commit();
        return Get(id)!;
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, BacklogItemRow row)
    {
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"INSERT INTO BacklogItems ({Columns}) VALUES ($id, $seq, $title, $intent, $scope, $wordSet, $words, " +
            "$effect, $rung, $tried, $cites, $question, $parent, $position, $by, $session, $created, $updatedBy, $updated, " +
            "$closedKind, $closedText, $closedGuide, $closedRefKind, $closedRef, $closedBy, $closedUtc);";
        var p = insert.Parameters;
        p.AddWithValue("$id", row.ItemId);
        p.AddWithValue("$seq", row.Seq);
        p.AddWithValue("$title", row.Title);
        p.AddWithValue("$intent", Db(row.Intent));
        p.AddWithValue("$scope", Db(row.Scope));
        p.AddWithValue("$wordSet", Db(row.WordSet));
        p.AddWithValue("$words", System.Text.Json.JsonSerializer.Serialize(row.Words, Json));
        p.AddWithValue("$effect", Db(row.Effect));
        p.AddWithValue("$rung", Db(row.Rung));
        p.AddWithValue("$tried", System.Text.Json.JsonSerializer.Serialize(row.RungTried, Json));
        p.AddWithValue("$cites", System.Text.Json.JsonSerializer.Serialize(row.Cites, Json));
        p.AddWithValue("$question", row.IsQuestion ? 1 : 0);
        p.AddWithValue("$parent", Db(row.ParentId));
        p.AddWithValue("$position", row.Position);
        p.AddWithValue("$by", row.CreatedBy);
        p.AddWithValue("$session", Db(row.CreatedSession));
        p.AddWithValue("$created", row.CreatedUtc);
        p.AddWithValue("$updatedBy", row.UpdatedBy);
        p.AddWithValue("$updated", row.UpdatedUtc);
        p.AddWithValue("$closedKind", Db(row.ClosedKind));
        p.AddWithValue("$closedText", Db(row.ClosedText));
        p.AddWithValue("$closedGuide", Db(row.ClosedGuide));
        p.AddWithValue("$closedRefKind", Db(row.ClosedRefKind));
        p.AddWithValue("$closedRef", Db(row.ClosedRef));
        p.AddWithValue("$closedBy", Db(row.ClosedBy));
        p.AddWithValue("$closedUtc", Db(row.ClosedUtc));
        insert.ExecuteNonQuery();
    }

    // The place a child takes under a parent: the end, or the asked slot with later siblings moved down.
    private static int Place(SqliteConnection connection, SqliteTransaction transaction, string? parentId, int? at, string? moving)
    {
        var filter = parentId is null ? "ParentId IS NULL" : "ParentId = $parent";
        var exclude = moving is null ? "" : " AND ItemId <> $moving";
        (string, object)[] args = [.. (parentId is null ? [] : new[] { ("$parent", (object)parentId) }),
            .. (moving is null ? [] : new[] { ("$moving", (object)moving) })];
        var last = Convert.ToInt32(Scalar(connection, transaction,
            $"SELECT COALESCE(MAX(Position), 0) FROM BacklogItems WHERE {filter}{exclude};", args), CultureInfo.InvariantCulture);
        if (at is not { } slot || slot > last) return last + 1;
        slot = Math.Max(1, slot);
        using var shift = connection.CreateCommand();
        shift.Transaction = transaction;
        shift.CommandText = $"UPDATE BacklogItems SET Position = Position + 1 WHERE {filter}{exclude} AND Position >= $at;";
        foreach (var (name, value) in args) shift.Parameters.AddWithValue(name, value);
        shift.Parameters.AddWithValue("$at", slot);
        shift.ExecuteNonQuery();
        return slot;
    }

    /// <summary>The item with this id (any case), or null.</summary>
    public BacklogItemRow? Get(string itemId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM BacklogItems WHERE ItemId = $id;";
        command.Parameters.AddWithValue("$id", itemId.Trim().ToUpperInvariant());
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>Every item in id order.</summary>
    public IReadOnlyList<BacklogItemRow> AllItems()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM BacklogItems ORDER BY Seq;";
        using var reader = command.ExecuteReader();
        var rows = new List<BacklogItemRow>();
        while (reader.Read()) rows.Add(Read(reader));
        return rows;
    }

    /// <summary>Applies an edit, moving the item when its parent or position changes.</summary>
    public BacklogItemRow Edit(string itemId, ItemEdit edit, string by)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = Get(itemId)!;
        var parent = edit.ClearParent ? null : edit.ParentId ?? current.ParentId;
        var moved = edit.ClearParent || edit.ParentId is not null || edit.At is not null;
        var position = moved ? Place(connection, transaction, parent, edit.At, current.ItemId) : current.Position;
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE BacklogItems SET Title = $title, Intent = $intent, Scope = $scope, Rung = $rung, RungTriedJson = $tried, " +
            "ParentId = $parent, Position = $position, UpdatedBy = $by, UpdatedUtc = $now WHERE ItemId = $id;";
        update.Parameters.AddWithValue("$title", edit.Title ?? current.Title);
        update.Parameters.AddWithValue("$intent", Db(edit.Intent ?? current.Intent));
        update.Parameters.AddWithValue("$scope", Db(edit.Scope ?? current.Scope));
        update.Parameters.AddWithValue("$rung", Db(edit.Rung ?? current.Rung));
        update.Parameters.AddWithValue("$tried", System.Text.Json.JsonSerializer.Serialize(edit.RungTried ?? current.RungTried, Json));
        update.Parameters.AddWithValue("$parent", Db(parent));
        update.Parameters.AddWithValue("$position", position);
        update.Parameters.AddWithValue("$by", by);
        update.Parameters.AddWithValue("$now", Now());
        update.Parameters.AddWithValue("$id", current.ItemId);
        update.ExecuteNonQuery();
        transaction.Commit();
        return Get(current.ItemId)!;
    }

    /// <summary>
    /// Stores a new item that carries its ladder record and is linked <c>resolves</c> from <paramref name="ownerId"/>, in one
    /// transaction, so a crash leaves both or neither.
    /// </summary>
    public BacklogItemRow AddResolvedBy(NewItem item, IReadOnlyList<int> tried, string ownerId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var seq = Convert.ToInt32(Scalar(connection, transaction, "SELECT COALESCE(MAX(Seq), 0) + 1 FROM BacklogItems;"),
            CultureInfo.InvariantCulture);
        var id = "BI-" + seq.ToString(CultureInfo.InvariantCulture);
        var position = Place(connection, transaction, item.ParentId, item.At, null);
        var now = Now();
        Insert(connection, transaction, new BacklogItemRow(id, seq, item.Title, item.Intent, item.Scope, item.WordSet, item.Words,
            item.Effect, item.Rung, tried, item.Cites ?? [], item.IsQuestion, item.ParentId, position, item.CreatedBy, item.Session,
            now, item.CreatedBy, now, null, null, null, null, null, null, null));
        using var link = connection.CreateCommand();
        link.Transaction = transaction;
        link.CommandText = "INSERT INTO BacklogLinks (OwnerId, Kind, Ref, Text, CreatedBy, CreatedUtc, ClearedUtc, Answer) " +
            "VALUES ($owner, $kind, $ref, NULL, $by, $created, NULL, NULL);";
        link.Parameters.AddWithValue("$owner", Owner(ownerId));
        link.Parameters.AddWithValue("$kind", BacklogLinkKinds.Resolves);
        link.Parameters.AddWithValue("$ref", id);
        link.Parameters.AddWithValue("$by", item.CreatedBy);
        link.Parameters.AddWithValue("$created", now);
        link.ExecuteNonQuery();
        transaction.Commit();
        return Get(id)!;
    }

    /// <summary>Writes the ladder record an item carries: the rung used and every rung tried before it. A null rung clears both.</summary>
    public void SetLadder(string itemId, int? rung, IReadOnlyList<int> tried, string by)
    {
        using var connection = _database.OpenConnection();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE BacklogItems SET Rung = $rung, RungTriedJson = $tried, UpdatedBy = $by, UpdatedUtc = $now WHERE ItemId = $id;";
        update.Parameters.AddWithValue("$rung", Db(rung));
        update.Parameters.AddWithValue("$tried", System.Text.Json.JsonSerializer.Serialize(tried, Json));
        update.Parameters.AddWithValue("$by", by);
        update.Parameters.AddWithValue("$now", Now());
        update.Parameters.AddWithValue("$id", itemId.Trim().ToUpperInvariant());
        update.ExecuteNonQuery();
    }

    /// <summary>One close to write: the item, how it closed and, for a drop, what replaced it.</summary>
    public sealed record ItemClose(string ItemId, string Kind, string Text, string? Guide, string? RefKind, string? Ref, string By);

    /// <summary>Closes the item by hand, as done, answered or dropped.</summary>
    public BacklogItemRow Close(string itemId, string kind, string text, string? guide, string? refKind, string? reference, string by)
    {
        CloseAll([new ItemClose(itemId, kind, text, guide, refKind, reference, by)]);
        return Get(itemId)!;
    }

    /// <summary>Closes every listed item in one transaction, so a cascade is written whole or not at all.</summary>
    public void CloseAll(IReadOnlyList<ItemClose> closes)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var now = Now();
        foreach (var close in closes)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE BacklogItems SET ClosedKind = $kind, ClosedText = $text, ClosedGuide = $guide, " +
                "ClosedRefKind = $refKind, ClosedRef = $ref, ClosedBy = $by, ClosedUtc = $now, UpdatedBy = $by, UpdatedUtc = $now " +
                "WHERE ItemId = $id;";
            update.Parameters.AddWithValue("$kind", close.Kind);
            update.Parameters.AddWithValue("$text", close.Text);
            update.Parameters.AddWithValue("$guide", Db(close.Guide));
            update.Parameters.AddWithValue("$refKind", Db(close.RefKind));
            update.Parameters.AddWithValue("$ref", Db(close.Ref));
            update.Parameters.AddWithValue("$by", close.By);
            update.Parameters.AddWithValue("$now", now);
            update.Parameters.AddWithValue("$id", close.ItemId.Trim().ToUpperInvariant());
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>A link to store as exported; the owner is an item, or a Proposal for a resolves link.</summary>
    public sealed record ImportedLink(
        string OwnerId, string Kind, string Ref, string? Text, string By, string? CreatedUtc, string? ClearedUtc, string? Answer);

    /// <summary>Stores label definitions, items, their labels and their links in one transaction; items whose ids are held are not listed.</summary>
    public void ImportAll(
        IReadOnlyList<(string Name, string Description)> labels, IReadOnlyList<BacklogItemRow> items,
        IReadOnlyList<(string ItemId, string Label)> itemLabels, IReadOnlyList<ImportedLink> links)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var (name, description) in labels)
            Run(connection, transaction, "INSERT INTO BacklogLabels (Name, Description) VALUES ($name, $description) " +
                "ON CONFLICT(Name) DO UPDATE SET Description = excluded.Description;", ("$name", name), ("$description", description));
        foreach (var row in items) Insert(connection, transaction, row);
        foreach (var (itemId, label) in itemLabels)
            Run(connection, transaction, "INSERT OR IGNORE INTO BacklogOwnerLabels (OwnerId, Label) VALUES ($id, $label);",
                ("$id", itemId.ToUpperInvariant()), ("$label", label));
        foreach (var link in links)
            Run(connection, transaction, "INSERT INTO BacklogLinks (OwnerId, Kind, Ref, Text, CreatedBy, CreatedUtc, ClearedUtc, Answer) " +
                "VALUES ($id, $kind, $ref, $text, $by, $created, $cleared, $answer);", ("$id", Owner(link.OwnerId)), ("$kind", link.Kind),
                ("$ref", link.Ref), ("$text", Db(link.Text)), ("$by", link.By), ("$created", link.CreatedUtc ?? Now()),
                ("$cleared", Db(link.ClearedUtc)), ("$answer", Db(link.Answer)));
        transaction.Commit();
    }

    private static void Run(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object)[] args)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    /// <summary>Every defined label in name order.</summary>
    public IReadOnlyList<(string Name, string Description)> Labels()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name, Description FROM BacklogLabels ORDER BY Name;";
        using var reader = command.ExecuteReader();
        var labels = new List<(string, string)>();
        while (reader.Read()) labels.Add((reader.GetString(0), reader.GetString(1)));
        return labels;
    }

    /// <summary>Defines a label, or changes its description.</summary>
    public void DefineLabel(string name, string description)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO BacklogLabels (Name, Description) VALUES ($name, $description) " +
            "ON CONFLICT(Name) DO UPDATE SET Description = excluded.Description;";
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$description", description);
        command.ExecuteNonQuery();
    }

    /// <summary>Puts a label on an item or Proposal; a label already there stays.</summary>
    public void AddLabel(string itemId, string label)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO BacklogOwnerLabels (OwnerId, Label) VALUES ($id, $label);";
        command.Parameters.AddWithValue("$id", Owner(itemId));
        command.Parameters.AddWithValue("$label", label);
        command.ExecuteNonQuery();
    }

    /// <summary>Takes a label off an item.</summary>
    public void RemoveLabel(string itemId, string label)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM BacklogOwnerLabels WHERE OwnerId = $id AND Label = $label;";
        command.Parameters.AddWithValue("$id", Owner(itemId));
        command.Parameters.AddWithValue("$label", label);
        command.ExecuteNonQuery();
    }

    /// <summary>The labels on an item in name order.</summary>
    public IReadOnlyList<string> LabelsOf(string itemId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Label FROM BacklogOwnerLabels WHERE OwnerId = $id ORDER BY Label;";
        command.Parameters.AddWithValue("$id", Owner(itemId));
        using var reader = command.ExecuteReader();
        var labels = new List<string>();
        while (reader.Read()) labels.Add(reader.GetString(0));
        return labels;
    }

    /// <summary>Every (item, label) pair, for a list that shows labels without a query per row.</summary>
    public ILookup<string, string> AllItemLabels()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT OwnerId, Label FROM BacklogOwnerLabels ORDER BY Label;";
        using var reader = command.ExecuteReader();
        var pairs = new List<(string, string)>();
        while (reader.Read()) pairs.Add((reader.GetString(0), reader.GetString(1)));
        return pairs.ToLookup(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal);
    }

    /// <summary>Adds a link and returns it; the caller has already refused a duplicate open one.</summary>
    public BacklogLinkRow AddLink(string itemId, string kind, string reference, string? text, string by, string? createdUtc = null,
        string? clearedUtc = null, string? answer = null)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO BacklogLinks (OwnerId, Kind, Ref, Text, CreatedBy, CreatedUtc, ClearedUtc, Answer) " +
            "VALUES ($id, $kind, $ref, $text, $by, $created, $cleared, $answer); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$id", Owner(itemId));
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$ref", reference);
        command.Parameters.AddWithValue("$text", Db(text));
        command.Parameters.AddWithValue("$by", by);
        command.Parameters.AddWithValue("$created", createdUtc ?? Now());
        command.Parameters.AddWithValue("$cleared", Db(clearedUtc));
        command.Parameters.AddWithValue("$answer", Db(answer));
        var id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        return LinksOf(itemId).Single(link => link.LinkId == id);
    }

    // Rows a Proposal owns whose reference is an issue number; an old item's own rows are left as they are.
    private const string ProposalRowsNaming = "UPPER(Ref) = UPPER($old) AND UPPER(OwnerId) NOT LIKE 'BI-%' " +
        "AND Kind IN ('resolves', 'blocked-by', 'found-during', 'follow-up-of')";

    /// <summary>How many Proposals hold a link whose reference is <paramref name="reference"/>.</summary>
    public int ProposalsNaming(string reference)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(DISTINCT OwnerId) FROM BacklogLinks WHERE " + ProposalRowsNaming + ";";
        command.Parameters.AddWithValue("$old", reference);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Points every Proposal link naming <paramref name="reference"/> at <paramref name="target"/>; returns how many Proposals had one.</summary>
    public int RepointProposalLinks(string reference, string target)
    {
        var owners = ProposalsNaming(reference);
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BacklogLinks SET Ref = $new WHERE " + ProposalRowsNaming + ";";
        command.Parameters.AddWithValue("$old", reference);
        command.Parameters.AddWithValue("$new", target);
        command.ExecuteNonQuery();
        return owners;
    }

    /// <summary>Removes an open link of the kind and reference; true when one was there.</summary>
    public bool RemoveLink(string itemId, string kind, string reference)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM BacklogLinks WHERE OwnerId = $id AND Kind = $kind AND Ref = $ref AND ClearedUtc IS NULL;";
        command.Parameters.AddWithValue("$id", Owner(itemId));
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$ref", reference);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>Clears an open needs-decision link, keeping its row with the answer; true when one was there.</summary>
    public bool ClearDecision(string itemId, string role, string? answer)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BacklogLinks SET ClearedUtc = $now, Answer = $answer WHERE OwnerId = $id AND Kind = 'needs-decision' " +
            "AND Ref = $ref COLLATE NOCASE AND ClearedUtc IS NULL;";
        command.Parameters.AddWithValue("$now", Now());
        command.Parameters.AddWithValue("$answer", Db(answer));
        command.Parameters.AddWithValue("$id", Owner(itemId));
        command.Parameters.AddWithValue("$ref", role);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>The links of an item, oldest first.</summary>
    public IReadOnlyList<BacklogLinkRow> LinksOf(string itemId) => ReadLinks("WHERE OwnerId = $id", ("$id", Owner(itemId)));

    /// <summary>Every link of every item, oldest first.</summary>
    public IReadOnlyList<BacklogLinkRow> AllLinks() => ReadLinks("");

    private IReadOnlyList<BacklogLinkRow> ReadLinks(string where, params (string, object)[] args)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT LinkId, OwnerId, Kind, Ref, Text, CreatedBy, CreatedUtc, ClearedUtc, Answer FROM BacklogLinks " +
            where + " ORDER BY LinkId;";
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var links = new List<BacklogLinkRow>();
        while (reader.Read())
            links.Add(new BacklogLinkRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                Str(reader, 4), reader.GetString(5), reader.GetString(6), Str(reader, 7), Str(reader, 8)));
        return links;
    }

    /// <summary>The id and status of the Draft or Proposal named by id or Draft name, or null when there is none.</summary>
    public (string ProposalId, string Status)? FindProposal(string idOrDraftName)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, Status FROM Proposals WHERE ProposalId = $name OR DraftName = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", idOrDraftName.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    /// <summary>The stored status of every Proposal, by id; a discarded Draft is absent.</summary>
    public IReadOnlyDictionary<string, string> ProposalStatuses()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, Status FROM Proposals;";
        using var reader = command.ExecuteReader();
        var statuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) statuses[reader.GetString(0)] = reader.GetString(1);
        return statuses;
    }

    // Items are keyed upper case; a Proposal that owns a link is keyed by its case-sensitive id.
    private static string Owner(string id) =>
        System.Text.RegularExpressions.Regex.IsMatch(id, @"^BI-\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            ? id.ToUpperInvariant() : id;

    private static object? Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object)[] args)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        return command.ExecuteScalar();
    }

    private static object Db(object? value) => value ?? DBNull.Value;

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static BacklogItemRow Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetInt32(1), r.GetString(2), Str(r, 3), Str(r, 4), Str(r, 5),
        System.Text.Json.JsonSerializer.Deserialize<List<BacklogWord>>(r.GetString(6), Json) ?? [], Str(r, 7),
        r.IsDBNull(8) ? null : r.GetInt32(8), System.Text.Json.JsonSerializer.Deserialize<List<int>>(r.GetString(9), Json) ?? [],
        System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(10), Json) ?? [], r.GetInt32(11) == 1, Str(r, 12),
        r.GetInt32(13), r.GetString(14), Str(r, 15), r.GetString(16), r.GetString(17), r.GetString(18), Str(r, 19), Str(r, 20),
        Str(r, 21), Str(r, 22), Str(r, 23), Str(r, 24), Str(r, 25));

    private string Now() => _clock.GetUtcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
