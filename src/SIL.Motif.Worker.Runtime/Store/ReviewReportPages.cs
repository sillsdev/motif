using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Runtime.Review;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Worker.Store;

/// <summary>Requests one bounded child list belonging to an exact report case.</summary>
public sealed record ReviewChildPageRequest(string ProjectKey, ReviewReportId ReportId, string Kind,
    string CaseKey, string? Cursor = null, int Limit = 50)
{
    /// <summary>The named set that owns a requested cell's variants.</summary>
    public string? SetId { get; init; }
    /// <summary>Restricts captured readings to the selected side.</summary>
    public Side? Side { get; init; }
}

public sealed partial class ReviewReportRepository
{
    private sealed class ReviewPageBuffer(int limit)
    {
        public List<ReviewRow> Items { get; } = [];
        public int Bytes { get; private set; } = 16 * 1024;
        public bool Partial { get; private set; }
        public bool More { get; private set; }
        public void MarkMore() => More = true;

        public bool TryAdd(ReviewRow row)
        {
            if (Items.Count == limit) { More = true; return false; }
            var size = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(row, ReviewJson.Options).Length;
            if (Items.Count > 0 && Bytes + size > PageBytes) { More = true; return false; }
            if (Bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (Bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                Partial = true;
            }
            Bytes += size;
            Items.Add(row);
            return true;
        }
    }

    private const int PageBytes = 192 * 1024;
    private static readonly HashSet<string> WordSections = new(StringComparer.Ordinal)
        { "wordforms", "controls", "negative-controls", "incomplete" };

    /// <summary>Reads a deterministic, report-bound page without recomputing the Trial.</summary>
    public ReviewPage ReadPage(ReviewPageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Validate() is { } problem) throw new ArgumentException(problem, nameof(request));
        if (!WordSections.Contains(request.Section) && request.Section is not ("sampled-tokens" or "paradigm-cells") &&
            !ReviewReportPages.IsEventSection(request.Section))
            throw new ArgumentException("Unknown review section.", nameof(request));
        var digest = ReviewReportCursor.FilterDigest(request);
        var last = request.Cursor is null ? null : ReviewReportCursor.Decode(request.Cursor, request.ProjectKey,
            request.ReportId.Value, request.Section, digest).Last;
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var header = RequireDetail(connection, transaction, request.ProjectKey, request.ReportId);
        var result = request.Section switch
        {
            "sampled-tokens" => ReadTokens(connection, transaction, header, request, digest, last),
            "controls" or "negative-controls" => ReadControlMemberships(connection, transaction, header, request, digest, last),
            "paradigm-cells" => ReadCells(connection, transaction, header, request, digest, last),
            _ when ReviewReportPages.IsEventSection(request.Section) => ReadSectionRows(connection, transaction, header, request, digest, last),
            _ => ReadWords(connection, transaction, header, request, digest, last),
        };
        transaction.Commit();
        return result;
    }

    /// <summary>Reads a bounded shortlist ordered by captured sample weight and membership count.</summary>
    public IReadOnlyList<ReviewWordRow> ReadFailureSamples(ReviewPageRequest request, int limit)
    {
        if (limit is < 0 or > 30 || !WordSections.Contains(request.Section))
            throw new ArgumentException("Invalid failure sample request.", nameof(request));
        if (limit == 0) return [];
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var header = RequireDetail(connection, transaction, request.ProjectKey, request.ReportId);
            var words = WordsOf(connection, transaction, header, request.ReportId);
            var args = FilterArguments(request).ToList();
            args.Add(("$report", request.ReportId.Value));
            var sql = "SELECT c.CaseKey,c.Word,c.WritingSystemId FROM ReviewReportCases c WHERE c.ReportId=$report" + WordFilter(request) +
                " ORDER BY (SELECT SUM(json_extract(m.FactsJson,'$.weight')) FROM ReviewReportMemberships m " +
                "WHERE m.ReportId=c.ReportId AND m.CaseKey=c.CaseKey AND m.Role='sampled-tokens') DESC, " +
                "(SELECT COUNT(*) FROM ReviewReportMemberships m WHERE m.ReportId=c.ReportId AND m.CaseKey=c.CaseKey) DESC, " +
                "c.WordSort,c.WritingSystemSort,c.CaseKey;";
            using var command = PageCommand(connection, transaction, sql, args.ToArray());
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var word = words.Of(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
                if (!found.TryGetValue(word, out var keys))
                {
                    found[word] = keys = [];
                    order.Add(word);
                }
                keys.Add(reader.GetString(0));
            }
        }
        return order.Take(limit).Select(word => OneRow(found[word]
            .Select(key => ReadWord(request.ProjectKey, request.ReportId, key, 1).Row).ToArray())).ToArray();
    }

    /// <summary>Shortlists distinct affected forms by their sampled weight and retains bounded positions.</summary>
    public (long Forms, long Positions, IReadOnlyList<ReviewWordRow> Samples) ReadSampledFailureForms(
        ReviewPageRequest request, int limit)
    {
        if (request.Section != "sampled-tokens" || limit is < 0 or > 5)
            throw new ArgumentException("Invalid sampled failure request.", nameof(request));
        var cases = new List<(string Word, string Key, long Positions, long Weight)>();
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var header = RequireDetail(connection, transaction, request.ProjectKey, request.ReportId);
            var words = WordsOf(connection, transaction, header, request.ReportId);
            var args = FilterArguments(request).ToList();
            args.Add(("$report", request.ReportId.Value));
            var setFilter = request.Set is null ? "" : " AND m.SetId IN (SELECT value FROM json_each($set))";
            var grouped = "WITH weights AS MATERIALIZED (SELECT m.CaseKey,COUNT(*) AS Positions," +
                "SUM(json_extract(m.FactsJson,'$.weight')) AS Weight FROM ReviewReportMemberships m " +
                "WHERE m.ReportId=$report AND m.Role='sampled-tokens'" + setFilter + " GROUP BY m.CaseKey) ";
            var source = " FROM weights w JOIN ReviewReportCases c ON c.ReportId=$report AND c.CaseKey=w.CaseKey WHERE 1=1" + WordFilter(request);
            using var command = PageCommand(connection, transaction, grouped +
                "SELECT c.Word,c.WritingSystemId,c.CaseKey,w.Positions,w.Weight" + source +
                " ORDER BY c.WordSort,c.WritingSystemSort,c.CaseKey;", args.ToArray());
            using var reader = command.ExecuteReader();
            while (reader.Read())
                cases.Add((words.Of(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)), reader.GetString(2),
                    reader.GetInt64(3), reader.IsDBNull(4) ? 0 : reader.GetInt64(4)));
        }
        var forms = cases.GroupBy(item => item.Word, StringComparer.Ordinal).Select(word => (
            Keys: word.Select(item => item.Key).ToArray(), Positions: word.Sum(item => item.Positions),
            Weight: word.Sum(item => item.Weight))).ToArray();
        var samples = new List<ReviewWordRow>();
        var bytes = 16 * 1024;
        foreach (var (keys, total, _) in forms.OrderByDescending(item => item.Weight)
                     .ThenByDescending(item => item.Positions).Take(limit))
        {
            var word = OneRow(keys.Select(key => ReadWord(request.ProjectKey, request.ReportId, key, 1).Row).ToArray());
            var examples = new List<TokenRow>();
            using var connection = _database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT FactsJson FROM ReviewReportMemberships WHERE ReportId=$report AND CaseKey IN (SELECT value FROM json_each($cases)) AND Role='sampled-tokens'" +
                (request.Set is null ? "" : " AND SetId IN (SELECT value FROM json_each($set))") + " ORDER BY CaseKey,Ordinal LIMIT 3;";
            command.Parameters.AddWithValue("$report", request.ReportId.Value);
            command.Parameters.AddWithValue("$cases", JsonSerializer.Serialize(keys));
            if (request.Set is not null) command.Parameters.AddWithValue("$set", SelectorValues(request.Set));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var member = JsonSerializer.Deserialize<ReviewMembership>(reader.GetString(0), ReviewJson.Options)
                    ?? throw new InvalidDataException("Invalid membership index.");
                examples.Add(new TokenRow(member.CaseId, word.WordKey, member.OccurrenceId ?? member.CaseId,
                    member.Weight, Excerpt(member.SourceLocator ?? ""), word.Before, word.After, word.Links));
            }
            var sample = word with { SamplePositions = examples, SamplePositionsTotal = total,
                Links = word.Links.Append(ChildLink(request.ProjectKey, request.ReportId, word.CaseKey, "memberships")).ToArray() };
            int Size() => JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(sample, ReviewJson.Options).Length;
            while (examples.Count > 0 && bytes + Size() > PageBytes) examples.RemoveAt(examples.Count - 1);
            if (bytes + Size() > PageBytes) sample = (ReviewWordRow)StubRow(sample);
            var size = Size();
            if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
            bytes += size;
            samples.Add(sample);
        }
        return (forms.LongLength, forms.Sum(item => item.Positions), samples);
    }

    /// <summary>Counts retained new warning or finding rows by their producer-backed group.</summary>
    public IReadOnlyList<(string Group, long Count)> ReadFailureEventGroups(string project, ReviewReportId report, string section)
    {
        if (section is not ("warnings" or "parsimony")) throw new ArgumentException("Invalid event section.", nameof(section));
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireDetail(connection, transaction, project, report);
        var key = ReviewReportPages.SectionKey(section);
        using var available = PageCommand(connection, transaction,
            "SELECT 1 FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND Ordinal=-1;",
            ("$report", report.Value), ("$case", key));
        if (available.ExecuteScalar() is null) throw new ReviewDetailUnavailableException();
        using var command = PageCommand(connection, transaction,
            "SELECT json_extract(FactsJson,'$.group'),COUNT(*) FROM ReviewReportEvents " +
            "WHERE ReportId=$report AND CaseKey=$case AND Ordinal>=0 " +
            "AND EXISTS (SELECT 1 FROM json_each(FactsJson,'$.flags') WHERE value='new-warnings-or-parsimony') " +
            "GROUP BY json_extract(FactsJson,'$.group') ORDER BY 1;", ("$report", report.Value), ("$case", key));
        using var reader = command.ExecuteReader();
        var result = new List<(string, long)>();
        while (reader.Read()) if (!reader.IsDBNull(0)) result.Add((reader.GetString(0), reader.GetInt64(1)));
        return result;
    }

    /// <summary>Finds exact case identities for a word or case selector in one retained report.</summary>
    public IReadOnlyList<string> FindCases(string project, ReviewReportId report, string? word, string? caseKey)
    {
        if ((word is null) == (caseKey is null)) throw new ArgumentException("Select exactly one word or case.");
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var header = RequireDetail(connection, transaction, project, report);
        using var command = PageCommand(connection, transaction,
            "SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$report AND " +
            (caseKey is null ? "WordSort=$value" : "CaseKey=$value") + " ORDER BY CaseKey;",
            ("$report", report.Value), ("$value", caseKey is null
                ? Encoding.BigEndianUnicode.GetBytes(word!.Normalize(NormalizationForm.FormD)) : caseKey));
        using var reader = command.ExecuteReader();
        var cases = new List<string>();
        while (reader.Read()) cases.Add(reader.GetString(0));
        if (header.IsDeltaIndexed)
        {
            var extra = SparseReportHydrator.FindMatchingCaseKeys(_database, connection, transaction,
                header.TrialJobId, word, caseKey, new HashSet<string>(cases, StringComparer.Ordinal));
            if (extra.Count > 0)
            {
                cases.AddRange(extra);
                cases.Sort(StringComparer.Ordinal);
            }
        }
        return cases;
    }

    /// <summary>Reads one exact case and its first bounded child pages.</summary>
    public WordView ReadWord(string project, ReviewReportId report, string caseKey, int limit = 50)
    {
        if (limit is < 1 or > 200 || string.IsNullOrWhiteSpace(caseKey)) throw new ArgumentException("Invalid case request.");
        ReviewWordRow row;
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var header = RequireDetail(connection, transaction, project, report);
            var request = new ReviewPageRequest(project, report, "wordforms", Limit: 1);
            var page = ReadWords(connection, transaction, header, request, ReviewReportCursor.FilterDigest(request), null, caseKey);
            row = page.Items.OfType<ReviewWordRow>().SingleOrDefault()
                ?? (header.IsDeltaIndexed ? SparseReportHydrator.TryBuildOmittedWordRow(
                    _database, connection, transaction, header, project, report, caseKey) : null)
                ?? throw new KeyNotFoundException("The report case was not found.");
        }
        ReviewPage Child(string kind) => ReadChildren(new ReviewChildPageRequest(project, report, kind, caseKey, Limit: limit));
        return new WordView(row, Child("memberships"), Child("expectations"), Child("readings"), Child("sources"), null);
    }

    /// <summary>Reads one case's retained indexed child references in a separate bounded page.</summary>
    public ReviewPage ReadChildren(ReviewChildPageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 1 or > 200 || string.IsNullOrWhiteSpace(request.ProjectKey) ||
            string.IsNullOrWhiteSpace(request.ReportId.Value) || string.IsNullOrWhiteSpace(request.CaseKey) ||
            request.Kind is not ("readings" or "expectations" or "sources" or "memberships" or "variants") ||
            request.Kind == "variants" && string.IsNullOrWhiteSpace(request.SetId) ||
            request.Side is not null && (request.Kind != "readings" || !Enum.IsDefined(request.Side.Value)))
            throw new ArgumentException("Invalid child page request.", nameof(request));
        var digest = request.Side is null ? "children-v1" : "children-v1/" + request.Side.Value.ToString().ToLowerInvariant();
        var parent = request.Kind == "variants" ? JsonSerializer.Serialize(new[] { request.SetId, request.CaseKey }) : request.CaseKey;
        var lastText = request.Cursor is null ? null : ReviewReportCursor.Decode(request.Cursor, request.ProjectKey,
            request.ReportId.Value, request.Kind, digest, request.Kind, parent).Last;
        if (request.Kind != "variants" && lastText is not null &&
            (!int.TryParse(lastText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0))
            throw new ReviewCursorInvalidException();
        var last = request.Kind == "variants" || lastText is null ? -1 : int.Parse(lastText, CultureInfo.InvariantCulture);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var header = RequireDetail(connection, transaction, request.ProjectKey, request.ReportId);
        if (request.Kind is "memberships" or "variants")
        {
            var page = request.Kind == "variants"
                ? ReadVariantChildren(connection, transaction, header, request, digest, lastText, parent)
                : ReadMembershipChildren(connection, transaction, header, request, digest, last);
            transaction.Commit();
            return page;
        }
        using var availability = PageCommand(connection, transaction,
            "SELECT FactsJson FROM ReviewReportCases WHERE ReportId=$report AND CaseKey=$case;",
            ("$report", request.ReportId.Value), ("$case", request.CaseKey));
        var factsJson = availability.ExecuteScalar() as string;
        if (factsJson is null)
        {
            if (header.IsDeltaIndexed)
            {
                if (request.Kind == "sources")
                    return new ReviewPage(request.Kind, digest, request.Kind, null, null, 0, request.Limit, null, ListAvailability.Unavailable, []);
                var deltaInputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId);
                if (deltaInputs is null)
                    return new ReviewPage(request.Kind, digest, request.Kind, null, null, 0, request.Limit, null, ListAvailability.Unavailable, []);
                if (deltaInputs.Cases.FirstOrDefault(c => string.Equals(c.CaseKey, request.CaseKey, StringComparison.Ordinal)) is { } planned)
                {
                    if (request.Kind == "expectations")
                    {
                        var evidence = SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header,
                            new HashSet<string>(StringComparer.Ordinal) { planned.Word });
                        evidence.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                        evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                        ListAvailability? availabilityOverride = planned.Assertions.Count == 0 ? null
                            : evidence.BeforeAvailable && evidence.AfterAvailable ? null
                            : evidence.BeforeAvailable || evidence.AfterAvailable ? ListAvailability.Partial
                            : ListAvailability.Unavailable;
                        return PageHydratedRows(request, digest, last,
                            SparseReportHydrator.BuildExpectationRows(planned, bw, aw), availabilityOverride);
                    }
                    var hydrated = SparseReportHydrator.TryBuildReadingRows(_database, connection, transaction, header, request.CaseKey, request.Side);
                    if (hydrated is null)
                        return new ReviewPage(request.Kind, digest, request.Kind, null, null, 0, request.Limit, null, ListAvailability.Unavailable, []);
                    return PageHydratedRows(request, digest, last, hydrated);
                }
            }
            throw new KeyNotFoundException("The review case was not found.");
        }
        var caseFacts = JsonSerializer.Deserialize<CaseIndexFacts>(factsJson, ReviewJson.Options)
            ?? throw new InvalidDataException("Invalid case index.");
        var eventKind = request.Kind switch
        {
            "readings" => "reading",
            "expectations" => "expectation",
            "sources" => "source",
            _ => throw new ArgumentException("Unknown review child kind.", nameof(request)),
        };
        var childAvailable = request.Kind switch
        {
            "readings" => caseFacts.ReadingsAvailable,
            "expectations" => caseFacts.ExpectationsAvailable,
            "sources" => caseFacts.SourcesAvailable,
            _ => false,
        };
        if (!childAvailable)
            return new ReviewPage(request.Kind, digest, request.Kind, null, null, 0, request.Limit, null, ListAvailability.Unavailable, []);
        using var count = PageCommand(connection, transaction, "SELECT COUNT(*) FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND json_extract(FactsJson,'$.kind')=$kind AND ($side IS NULL OR json_extract(FactsJson,'$.side')=$side);",
            ("$report", request.ReportId.Value), ("$case", request.CaseKey), ("$kind", eventKind),
            ("$side", request.Side?.ToString().ToLowerInvariant()));
        var total = (long)count.ExecuteScalar()!;
        if (total == 0 && request.Kind == "readings" && header.IsDeltaIndexed)
        {
            var expectedReadings = request.Side switch
            {
                Side.Before => caseFacts.BeforeReadings ?? 0,
                Side.After => caseFacts.AfterReadings ?? 0,
                _ => (caseFacts.BeforeReadings ?? 0) + (caseFacts.AfterReadings ?? 0),
            };
            var fallbackReadings = SparseReportHydrator.TryBuildReadingRows(_database, connection, transaction, header, request.CaseKey, request.Side);
            if (fallbackReadings is null || (fallbackReadings.Count == 0 && expectedReadings > 0))
                return new ReviewPage(request.Kind, digest, request.Kind, null, null, 0, request.Limit, null, ListAvailability.Unavailable, []);
            if (fallbackReadings.Count > 0)
                return PageHydratedRows(request, digest, last, fallbackReadings);
        }
        using var command = PageCommand(connection, transaction,
            "SELECT e.Ordinal,e.FactsJson,p.Payload FROM ReviewReportEvents e LEFT JOIN AssessmentWordPayloads p ON p.Hash = e.PayloadHash WHERE e.ReportId=$report AND e.CaseKey=$case AND json_extract(e.FactsJson,'$.kind')=$kind AND ($side IS NULL OR json_extract(e.FactsJson,'$.side')=$side) AND e.Ordinal>$last ORDER BY e.Ordinal LIMIT $limit;",
            ("$report", request.ReportId.Value), ("$case", request.CaseKey), ("$kind", eventKind), ("$side", request.Side?.ToString().ToLowerInvariant()),
            ("$last", last), ("$limit", request.Limit + 1));
        using var reader = command.ExecuteReader();
        var buf = new ReviewPageBuffer(request.Limit);
        var current = last;
        while (reader.Read())
        {
            using var reference = JsonDocument.Parse(reader.GetString(1));
            var artifact = reference.RootElement.GetProperty("digest").GetString() ?? throw new InvalidDataException("Invalid child reference.");
            var row = ReadStoredRow(reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2), artifact);
            if (request.Kind == "readings" && row is not ReadingRow || request.Kind == "expectations" && row is not ExpectationRow ||
                request.Kind == "sources" && row is not SourceRow) throw new InvalidDataException("A retained child has the wrong type.");
            if (!buf.TryAdd(row)) break;
            current = reader.GetInt32(0);
        }
        var next = buf.More ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Kind, digest, 1, current.ToString(CultureInfo.InvariantCulture), request.Kind, request.CaseKey)) : null;
        reader.Close();
        transaction.Commit();
        return new ReviewPage(request.Kind, digest, request.Kind, total, total, buf.Items.Count, request.Limit, next,
            buf.Partial ? ListAvailability.Partial : ListAvailability.Complete, buf.Items);
    }

    private static ReviewPage PageHydratedRows(
        ReviewChildPageRequest request, string digest, int last, IReadOnlyList<ReviewRow> rows,
        ListAvailability? availabilityOverride = null)
    {
        var buf = new ReviewPageBuffer(request.Limit);
        var current = last;
        for (var i = last + 1; i < rows.Count; i++)
        {
            if (!buf.TryAdd(rows[i])) break;
            current = i;
        }
        var next = buf.More ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Kind, digest, 1, current.ToString(CultureInfo.InvariantCulture), request.Kind, request.CaseKey)) : null;
        var availability = availabilityOverride ?? (buf.Partial ? ListAvailability.Partial : ListAvailability.Complete);
        return new ReviewPage(request.Kind, digest, request.Kind, rows.Count, rows.Count, buf.Items.Count, request.Limit, next,
            availability, buf.Items);
    }

    private ReviewPage ReadVariantChildren(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewChildPageRequest request, string digest, string? last, string parent)
    {
        var args = new List<(string, object?)> { ("$report", request.ReportId.Value), ("$set", request.SetId), ("$cell", request.CaseKey) };
        const string source = " FROM ReviewReportMemberships m JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey " +
            "WHERE m.ReportId=$report AND m.Role='paradigm-cells' AND m.SetId=$set AND m.CellId=$cell";
        var total = Count(connection, transaction, "SELECT COUNT(*)" + source, args);
        var tuple = last is null ? null : ReadTuple(last, 2);
        if (tuple is not null && (!int.TryParse(tuple[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) || ordinal < 0))
            throw new ReviewCursorInvalidException();
        var lastCase = tuple?[0];
        var lastOrdinal = tuple is null ? -1 : int.Parse(tuple[1], CultureInfo.InvariantCulture);

        var omitted = Array.Empty<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
        if (header.IsDeltaIndexed)
        {
            var inputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException();
            var materialKeys = SparseReportHydrator.ReadMaterialCaseKeys(connection, transaction, request.ReportId.Value);
            omitted = inputs.Cases
                .Where(c => !materialKeys.Contains(c.CaseKey))
                .SelectMany(c => c.Memberships.Select((m, idx) => (c, idx, m)))
                .Where(item => item.m.Role == "paradigm-cells" &&
                    string.Equals(item.m.SetId, request.SetId, StringComparison.Ordinal) &&
                    string.Equals(item.m.CellId, request.CaseKey, StringComparison.Ordinal))
                .OrderBy(item => item.c.CaseKey, StringComparer.Ordinal)
                .ThenBy(item => item.idx)
                .ToArray();
            total += omitted.Length;
        }
        var omittedPos = 0;
        if (lastCase is not null)
        {
            while (omittedPos < omitted.Length &&
                CompareCaseOrdinal(omitted[omittedPos].Planned.CaseKey, omitted[omittedPos].Ordinal, lastCase, lastOrdinal) <= 0)
                omittedPos++;
        }
        var prefetch = omitted.Skip(omittedPos).Take(request.Limit).Select(item => item.Planned.Word)
            .ToHashSet(StringComparer.Ordinal);
        var evidence = prefetch.Count == 0 ? null
            : SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header, prefetch);

        args.Add(("$case", lastCase));
        args.Add(("$ordinal", lastOrdinal));
        args.Add(("$limit", request.Limit + 1));
        using var command = PageCommand(connection, transaction,
            "SELECT m.CaseKey,m.Ordinal,m.FactsJson,c.WordKey,c.Word,c.WritingSystemId,c.FactsJson" + source +
            " AND ($case IS NULL OR (m.CaseKey,m.Ordinal)>($case,$ordinal)) ORDER BY m.CaseKey,m.Ordinal LIMIT $limit;", args.ToArray());
        using var reader = command.ExecuteReader();
        var dbHasRow = reader.Read();
        var items = new List<ReviewRow>();
        string? anchor = null;
        var bytes = 16 * 1024;
        var partial = false;
        var more = false;
        while (dbHasRow || omittedPos < omitted.Length)
        {
            if (items.Count == request.Limit) { more = true; break; }
            bool takeDb;
            if (!dbHasRow) takeDb = false;
            else if (omittedPos >= omitted.Length) takeDb = true;
            else takeDb = CompareCaseOrdinal(reader.GetString(0), reader.GetInt32(1),
                omitted[omittedPos].Planned.CaseKey, omitted[omittedPos].Ordinal) <= 0;
            ReviewRow row;
            string nextKey;
            int nextOrdinal;
            if (takeDb)
            {
                nextKey = reader.GetString(0);
                nextOrdinal = reader.GetInt32(1);
                var member = JsonSerializer.Deserialize<ReviewMembership>(reader.GetString(2), ReviewJson.Options) ?? throw new InvalidDataException("Invalid variant index.");
                var facts = JsonSerializer.Deserialize<CaseIndexFacts>(reader.GetString(6), ReviewJson.Options) ?? throw new InvalidDataException("Invalid case index.");
                var link = facts.ReadingsAvailable ? ChildLink(request.ProjectKey, request.ReportId, nextKey, "readings") : null;
                var memberLink = ChildLink(request.ProjectKey, request.ReportId, nextKey, "memberships/" + nextOrdinal.ToString(CultureInfo.InvariantCulture));
                var (beforeReadings, afterReadings) = ReadingTotals(connection, transaction, request.ReportId.Value, nextKey, facts.ReadingsAvailable);
                row = new ReviewWordRow(nextKey, reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    SideFacts(facts.Before, link, beforeReadings, facts.BeforeCounts), SideFacts(facts.After, link, afterReadings, facts.AfterCounts), facts.Flags,
                    CaseCauses(connection, transaction, request.ReportId.Value, nextKey, facts), [member.SetId], 1,
                    member.ExpectationIds.Distinct(StringComparer.Ordinal).LongCount(),
                    new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed,
                    link is null ? [memberLink] : [memberLink, link]);
            }
            else
            {
                var (planned, memberOrdinal, member) = omitted[omittedPos];
                nextKey = planned.CaseKey;
                nextOrdinal = memberOrdinal;
                evidence!.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                var wordRow = SparseReportHydrator.BuildWordRow(request.ProjectKey, request.ReportId, planned, bw, aw);
                var readingLink = wordRow.Links.FirstOrDefault(l => l.Name == "readings");
                var memberLink = ChildLink(request.ProjectKey, request.ReportId, nextKey, "memberships/" + memberOrdinal.ToString(CultureInfo.InvariantCulture));
                row = wordRow with
                {
                    SetIds = [member.SetId],
                    MembershipsTotal = 1,
                    ExpectationsTotal = member.ExpectationIds.Distinct(StringComparer.Ordinal).LongCount(),
                    Links = readingLink is null ? [memberLink] : [memberLink, readingLink],
                };
            }
            var size = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(row, ReviewJson.Options).Length;
            if (items.Count > 0 && bytes + size > PageBytes) { more = true; break; }
            if (bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                partial = true;
            }
            bytes += size;
            items.Add(row);
            anchor = JsonSerializer.Serialize(new[] { nextKey, nextOrdinal.ToString(CultureInfo.InvariantCulture) });
            if (takeDb) dbHasRow = reader.Read();
            else omittedPos++;
        }
        var next = more ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Kind, digest, 1, anchor!, request.Kind, parent)) : null;
        return new ReviewPage(request.Kind, digest, "variants", total, total, items.Count, request.Limit, next,
            partial ? ListAvailability.Partial : ListAvailability.Complete, items);
    }

    private ReviewPage ReadMembershipChildren(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewChildPageRequest request, string digest, int last)
    {
        using var exists = PageCommand(connection, transaction,
            "SELECT 1 FROM ReviewReportCases WHERE ReportId=$report AND CaseKey=$case;",
            ("$report", request.ReportId.Value), ("$case", request.CaseKey));
        if (exists.ExecuteScalar() is null)
        {
            if (header.IsDeltaIndexed && SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId) is { } inputs &&
                inputs.Cases.FirstOrDefault(c => string.Equals(c.CaseKey, request.CaseKey, StringComparison.Ordinal)) is { } planned)
            {
                if (planned.Memberships.Count == 0)
                    return new ReviewPage(request.Kind, digest, request.Kind, 0, 0, 0, request.Limit, null, ListAvailability.Complete, []);
                var evidence = SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header,
                    new HashSet<string>(StringComparer.Ordinal) { planned.Word });
                evidence.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                var delta = SparseReportHydrator.ClassifyCase(planned, bw, aw);
                var wordRow = SparseReportHydrator.BuildWordRow(request.ProjectKey, request.ReportId, planned, bw, aw);
                var readingLink = wordRow.Links.FirstOrDefault(l => l.Name == "readings");
                var hydratedRows = new ReviewRow[planned.Memberships.Count];
                for (var i = 0; i < planned.Memberships.Count; i++)
                {
                    var member = planned.Memberships[i];
                    if (member.Role == "sampled-tokens")
                        hydratedRows[i] = new TokenRow(member.CaseId, planned.WordKey, member.OccurrenceId ?? member.CaseId,
                            member.Weight, member.SourceLocator ?? "", wordRow.Before, wordRow.After,
                            readingLink is null ? [] : [readingLink]);
                    else if (member.Role == "paradigm-cells" && member.CellId is not null)
                        hydratedRows[i] = new CellRow(member.SetId, member.CellId, member.LexemeId ?? "", member.Features, 1,
                            delta is null ? CellOutcome.Unknown : VariantState(member.ExpectationIds, delta.Before),
                            delta is null ? CellOutcome.Unknown : VariantState(member.ExpectationIds, delta.After), []);
                    else
                        hydratedRows[i] = wordRow with
                        {
                            SetIds = [member.SetId],
                            MembershipsTotal = 1,
                            ExpectationsTotal = member.ExpectationIds.Distinct(StringComparer.Ordinal).LongCount(),
                            Links = readingLink is null ? [] : [readingLink],
                        };
                }
                return PageHydratedRows(request, digest, last, hydratedRows);
            }
            throw new KeyNotFoundException("The review case was not found.");
        }
        var args = new List<(string, object?)> { ("$report", request.ReportId.Value), ("$case", request.CaseKey) };
        const string source = " FROM ReviewReportMemberships m JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey " +
            "WHERE m.ReportId=$report AND m.CaseKey=$case";
        var total = Count(connection, transaction, "SELECT COUNT(*)" + source, args);
        args.Add(("$last", last));
        args.Add(("$limit", request.Limit + 1));
        using var command = PageCommand(connection, transaction,
            "SELECT m.Ordinal,m.FactsJson,c.WordKey,c.Word,c.WritingSystemId,c.FactsJson" + source +
            " AND m.Ordinal>$last ORDER BY m.Ordinal LIMIT $limit;", args.ToArray());
        using var reader = command.ExecuteReader();
        var items = new List<ReviewRow>();
        var current = last;
        var bytes = 16 * 1024;
        var partial = false;
        var more = false;
        while (reader.Read())
        {
            if (items.Count == request.Limit) { more = true; break; }
            var member = JsonSerializer.Deserialize<ReviewMembership>(reader.GetString(1), ReviewJson.Options) ?? throw new InvalidDataException("Invalid membership index.");
            var facts = JsonSerializer.Deserialize<CaseIndexFacts>(reader.GetString(5), ReviewJson.Options) ?? throw new InvalidDataException("Invalid case index.");
            var readingLink = facts.ReadingsAvailable ? ChildLink(request.ProjectKey, request.ReportId, request.CaseKey, "readings") : null;
            var (beforeReadings, afterReadings) = ReadingTotals(connection, transaction, request.ReportId.Value, request.CaseKey, facts.ReadingsAvailable);
            var before = SideFacts(facts.Before, readingLink, beforeReadings, facts.BeforeCounts);
            var after = SideFacts(facts.After, readingLink, afterReadings, facts.AfterCounts);
            ReviewRow row;
            if (member.Role == "sampled-tokens")
                row = new TokenRow(member.CaseId, reader.GetString(2), member.OccurrenceId ?? member.CaseId, member.Weight,
                    member.SourceLocator ?? "", before, after, readingLink is null ? [] : [readingLink]);
            else if (member.Role == "paradigm-cells" && member.CellId is not null)
                row = new CellRow(member.SetId, member.CellId, member.LexemeId ?? "", member.Features, 1,
                    VariantState(member.ExpectationIds, facts.Before), VariantState(member.ExpectationIds, facts.After), []);
            else
                row = new ReviewWordRow(request.CaseKey, reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), before, after, facts.Flags,
                    CaseCauses(connection, transaction, request.ReportId.Value, request.CaseKey, facts), [member.SetId], 1,
                    member.ExpectationIds.Distinct(StringComparer.Ordinal).LongCount(),
                    new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed,
                    readingLink is null ? [] : [readingLink]);
            var size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
            if (items.Count > 0 && bytes + size > PageBytes) { more = true; break; }
            if (bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                partial = true;
            }
            bytes += size;
            items.Add(row);
            current = reader.GetInt32(0);
        }
        var next = more ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Kind, digest, 1, current.ToString(CultureInfo.InvariantCulture), request.Kind, request.CaseKey)) : null;
        return new ReviewPage(request.Kind, digest, "memberships", total, total, items.Count, request.Limit, next,
            partial ? ListAvailability.Partial : ListAvailability.Complete, items);
    }

    private static CellOutcome VariantState(IReadOnlyList<string> ids, ReviewCaseSideFacts side)
    {
        if (ids.Any(side.MatchedExpectationIds.Contains)) return CellOutcome.Covered;
        return ids.Count > 0 && side.Completion == Completion.Complete && ids.All(side.MissingExpectationIds.Contains)
            ? CellOutcome.Uncovered : CellOutcome.Unknown;
    }

    private ReviewPage ReadSectionRows(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewPageRequest request, string digest, string? last)
    {
        var key = ReviewReportPages.SectionKey(request.Section);
        using (var available = PageCommand(connection, transaction,
            "SELECT 1 FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND Ordinal=-1;",
            ("$report", request.ReportId.Value), ("$case", key)))
            if (available.ExecuteScalar() is null) throw new ReviewDetailUnavailableException();
        if (last is not null && (!int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0 || parsed == int.MaxValue))
            throw new ReviewCursorInvalidException();
        var args = new List<(string, object?)> { ("$report", request.ReportId.Value), ("$case", key) };
        const string source = " FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND Ordinal>=0";
        var storedTotal = Count(connection, transaction, "SELECT COUNT(*)" + source, args);
        if (header.IsDeltaIndexed && request.Section == "parser-work" && storedTotal == 0)
        {
            var hydratedInputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException();
            var startIndex = (last is null ? -1 : int.Parse(last, CultureInfo.InvariantCulture)) + 1;
            var hydrated = SparseReportHydrator.BuildParserWorkPage(
                _database, connection, transaction, header, hydratedInputs, request, startIndex, request.Limit);
            var hydratedBuf = new ReviewPageBuffer(request.Limit);
            var hydratedAnchor = startIndex - 1;
            for (var idx = 0; idx < hydrated.PageRows.Count; idx++)
            {
                if (!hydratedBuf.TryAdd(hydrated.PageRows[idx])) break;
                hydratedAnchor = startIndex + idx;
            }
            if (!hydratedBuf.More && hydrated.HasMore) hydratedBuf.MarkMore();
            var hydratedNext = hydratedBuf.More ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
                request.Section, digest, 1, hydratedAnchor.ToString(CultureInfo.InvariantCulture), null, null)) : null;
            return new ReviewPage(request.Section, digest, ReviewReportPages.Unit(request.Section),
                hydrated.TotalInSection, hydrated.TotalMatching, hydratedBuf.Items.Count, request.Limit,
                hydratedNext, hydratedBuf.Partial ? ListAvailability.Partial : ListAvailability.Complete, hydratedBuf.Items);
        }
        var total = header.IsDeltaIndexed && request.Section == "parser-work"
            ? header.Summary.Summary.SectionCounts.FirstOrDefault(s => s.Section == "parser-work")?.Total ?? storedTotal
            : storedTotal;
        var filter = "";
        if (request.Set is not null) { filter += " AND (json_extract(FactsJson,'$.set') IN (SELECT value FROM json_each($set)) OR EXISTS (SELECT 1 FROM json_each(FactsJson,'$.sets') WHERE value IN (SELECT value FROM json_each($set))))"; args.Add(("$set", SelectorValues(request.Set))); }
        if (request.Outcome is not null)
        {
            var prefix = request.Section == "warnings" ? "warning/" : request.Section == "parsimony" ? "parsimony/" : null;
            if (prefix is not null && request.Outcome.StartsWith(prefix, StringComparison.Ordinal))
            {
                filter += " AND EXISTS (SELECT 1 FROM json_each(FactsJson,'$.flags') WHERE value='new-warnings-or-parsimony') AND json_extract(FactsJson,'$.group')=$group";
                args.Add(("$group", request.Outcome[prefix.Length..]));
            }
            else { filter += " AND json_extract(FactsJson,'$.outcome') IN (SELECT value FROM json_each($outcome))"; args.Add(("$outcome", SelectorValues(request.Outcome))); }
        }
        if (request.Flag is { } flag)
        {
            filter += " AND EXISTS (SELECT 1 FROM json_each(FactsJson,'$.flags') f WHERE f.value=$flag)";
            args.Add(("$flag", JsonSerializer.SerializeToElement(flag, ReviewJson.Options).GetString()));
        }
        if (request.Filter is "changed" or "review") filter += " AND json_extract(FactsJson,'$.changed')=1";
        if (request.Filter == "unchanged") filter += " AND json_extract(FactsJson,'$.changed')=0";
        if (request.Filter == "incomplete") filter += " AND json_extract(FactsJson,'$.incomplete')=1";
        var matching = Count(connection, transaction, "SELECT COUNT(*)" + source + filter, args);
        var lastOrdinal = last is null ? -1 : int.Parse(last, CultureInfo.InvariantCulture);
        args.Add(("$last", lastOrdinal));
        args.Add(("$limit", request.Limit + 1));
        using var command = PageCommand(connection, transaction,
            "SELECT e.Ordinal,e.FactsJson,p.Payload FROM ReviewReportEvents e LEFT JOIN AssessmentWordPayloads p ON p.Hash = e.PayloadHash WHERE e.ReportId=$report AND e.CaseKey=$case AND e.Ordinal>=0" +
            filter + " AND e.Ordinal>$last ORDER BY e.Ordinal LIMIT $limit;", args.ToArray());
        using var reader = command.ExecuteReader();
        var buf = new ReviewPageBuffer(request.Limit);
        var anchor = -1;
        while (reader.Read())
        {
            using var reference = JsonDocument.Parse(reader.GetString(1));
            var artifact = reference.RootElement.GetProperty("digest").GetString() ?? throw new InvalidDataException("Invalid section reference.");
            var row = ReadStoredRow(reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2), artifact);
            if (request.Section == "parser-work" && row is ReviewWordRow word)
                row = word with { Links = word.Links.Select(link => link.Arguments is null ? link :
                    link with { Arguments = link.Arguments with { Report = request.ReportId.Value } }).ToArray() };
            if (!ReviewReportPages.IsSectionRow(request.Section, row)) throw new InvalidDataException("A retained section row has the wrong type.");
            if (!buf.TryAdd(row)) break;
            anchor = reader.GetInt32(0);
        }
        var canHydrateUnchangedWork = header.IsDeltaIndexed && request.Section == "parser-work" &&
            request.Flag is null && request.Set is null &&
            request.Filter is (null or "unchanged") &&
            (request.Outcome is null || request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains("work-unchanged"));
        if (canHydrateUnchangedWork && SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId) is { } workInputs)
        {
            var storedKeys = new HashSet<string>(StringComparer.Ordinal);
            var maxStoredOrdinal = -1;
            using (var allWork = PageCommand(connection, transaction,
                "SELECT Ordinal, json_extract(FactsJson,'$.caseKey') FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND Ordinal>=0;",
                ("$report", request.ReportId.Value), ("$case", key)))
            using (var workReader = allWork.ExecuteReader())
                while (workReader.Read())
                {
                    maxStoredOrdinal = Math.Max(maxStoredOrdinal, workReader.GetInt32(0));
                    if (!workReader.IsDBNull(1) && workReader.GetString(1) is { Length: > 0 } storedCaseKey)
                        storedKeys.Add(storedCaseKey);
                }
            var startIdx = Math.Max(0, lastOrdinal - maxStoredOrdinal);
            var remainingLimit = buf.More ? 0 : Math.Max(0, request.Limit - buf.Items.Count);
            var unchanged = SparseReportHydrator.BuildUnchangedWorkPage(
                _database, connection, transaction, header, workInputs, storedKeys, startIdx, remainingLimit + 1);
            matching += unchanged.TotalUnchanged;
            if (!buf.More)
            {
                var added = 0;
                for (var idx = 0; idx < unchanged.PageRows.Count; idx++)
                {
                    ReviewRow row = unchanged.PageRows[idx] with
                    {
                        Links = unchanged.PageRows[idx].Links.Select(link => link.Arguments is null ? link :
                            link with { Arguments = link.Arguments with { Report = request.ReportId.Value } }).ToArray()
                    };
                    if (!buf.TryAdd(row)) break;
                    added++;
                    anchor = maxStoredOrdinal + 1 + startIdx + idx;
                }
                if (!buf.More && startIdx + added < unchanged.TotalUnchanged)
                    buf.MarkMore();
            }
        }
        var next = buf.More ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor.ToString(CultureInfo.InvariantCulture), null, null)) : null;
        return new ReviewPage(request.Section, digest, ReviewReportPages.Unit(request.Section), total, matching,
            buf.Items.Count, request.Limit, next, buf.Partial ? ListAvailability.Partial : ListAvailability.Complete, buf.Items);
    }

    private ReviewPage ReadWords(SqliteConnection connection, SqliteTransaction transaction, SparseReportHydrator.DeltaHeader header,
        ReviewPageRequest request, string digest, string? last, string? exactCase = null)
    {
        if (header.IsDeltaIndexed && exactCase is null && SparseReportHydrator.CanUseOmittedWordPage(request))
        {
            var inputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException();
            return ReadDeltaMergedWords(connection, transaction, header, inputs, request, digest, last);
        }
        var exact = exactCase is null ? "" : " AND c.CaseKey=$exact";
        var filter = WordFilter(request) + exact;
        var args = FilterArguments(request).ToList();
        if (exactCase is not null) args.Add(("$exact", exactCase));
        args.Add(("$report", request.ReportId.Value));
        var sectionFilter = WordFilter(request with { Set = null, Flag = null, Filter = null, Outcome = null }) + exact;
        var words = WordsOf(connection, transaction, header, request.ReportId);
        // An indexed report keeps rows only for the cases that changed, so its whole list comes from the inputs.
        var total = header.IsDeltaIndexed && exactCase is null && request.Section == "wordforms"
            ? (SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException()).Cases
                .Select(item => words.Of(item.Word, item.WritingSystemId)).Distinct(StringComparer.Ordinal).LongCount()
            : CountWords(connection, transaction, sectionFilter, args, words);
        var matching = CountWords(connection, transaction, filter, args, words);
        var tuple = last is null ? null : ReadTuple(last, 3);
        args.Add(("$word", tuple is null ? null : ReadSortKey(tuple[0])));
        args.Add(("$ws", tuple is null ? null : ReadSortKey(tuple[1])));
        args.Add(("$case", tuple?[2]));
        var sql = "SELECT c.CaseKey,c.WordKey,c.Word,c.WritingSystemId,c.FactsJson,c.WordSort,c.WritingSystemSort FROM ReviewReportCases c " +
            "WHERE c.ReportId=$report" + filter + " AND ($case IS NULL OR (c.WordSort,c.WritingSystemSort,c.CaseKey) > ($word,$ws,$case)) " +
            "ORDER BY c.WordSort,c.WritingSystemSort,c.CaseKey;";
        using var command = PageCommand(connection, transaction, sql, args.ToArray());
        using var reader = command.ExecuteReader();
        var buf = new ReviewPageBuffer(request.Limit);
        IEnumerable<(ReviewWordRow, string)> Cases()
        {
            while (reader.Read())
                yield return (ReadWordRow(connection, transaction, request.ProjectKey, request.ReportId, reader), RowAnchor(reader));
        }
        var anchor = AddWords(buf, Cases(), words);
        var next = buf.More ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor!, null, null)) : null;
        return new ReviewPage(request.Section, digest, "words", total, matching, buf.Items.Count, request.Limit, next,
            buf.Partial ? ListAvailability.Partial : ListAvailability.Complete, buf.Items);
    }

    private ReviewPage ReadDeltaMergedWords(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, FrozenReviewInputs inputs, ReviewPageRequest request,
        string digest, string? last)
    {
        var materialKeys = new HashSet<string>(StringComparer.Ordinal);
        using (var keyCmd = PageCommand(connection, transaction, "SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$report;",
            ("$report", request.ReportId.Value)))
        using (var keyReader = keyCmd.ExecuteReader())
            while (keyReader.Read()) materialKeys.Add(keyReader.GetString(0));

        var (parsedMap, hasUnpartitioned) = SparseReportHydrator.NeedsParsedCheckForOmitted(request)
            ? SparseReportHydrator.LoadParsedMap(_database, connection, transaction, header)
            : (null, false);
        if (SparseReportHydrator.NeedsParsedCheckForOmitted(request) && parsedMap is null)
            throw new ReviewDetailUnavailableException();
        var setFilter = SparseReportHydrator.ParseSetSelector(request.Set);
        var omittedList = new List<(int Index, (string WordSort, string WsSort, string CaseKey) SortKey)>(
            Math.Max(0, inputs.Cases.Count - materialKeys.Count));
        List<(int Index, ReviewPlannedCase Case)>? pendingAssertions = null;
        for (var i = 0; i < inputs.Cases.Count; i++)
        {
            var c = inputs.Cases[i];
            if (materialKeys.Contains(c.CaseKey)) continue;
            if (setFilter is not null && !c.Memberships.Any(m => setFilter.Contains(m.SetId))) continue;
            if (parsedMap is not null)
            {
                var isParsed = SparseReportHydrator.TryLookupParsed(parsedMap, hasUnpartitioned, c.WritingSystemId, c.Word, out var found) && found;
                if (!SparseReportHydrator.MatchesOmittedCase(request, isParsed))
                {
                    if (request.Filter == "review" && isParsed &&
                        SparseReportHydrator.HasEligibleReadingAssertion(c) &&
                        SparseReportHydrator.MatchesOmittedCase(request, isParsed: true, hasMissingExpectation: true))
                        (pendingAssertions ??= []).Add((i, c));
                    continue;
                }
            }
            omittedList.Add((i, (SparseReportHydrator.NormalizeSortText(c.Word), c.WritingSystemId ?? "", c.CaseKey)));
        }
        if (pendingAssertions is { Count: > 0 })
        {
            var missing = SparseReportHydrator.FindMissingExpectationCases(
                _database, connection, transaction, header, pendingAssertions.ConvertAll(p => p.Case));
            foreach (var (index, c) in pendingAssertions)
                if (missing.Contains(c.CaseKey))
                    omittedList.Add((index, (SparseReportHydrator.NormalizeSortText(c.Word), c.WritingSystemId ?? "", c.CaseKey)));
        }
        var omitted = omittedList.ToArray();
        Array.Sort(omitted, (a, b) => SparseReportHydrator.CompareCaseKeys(a.SortKey, b.SortKey));

        var tuple = last is null ? null : ReadTuple(last, 3);
        var lastSort = tuple is null ? ((string WordSort, string WsSort, string CaseKey)?)null
            : (Encoding.BigEndianUnicode.GetString(ReadSortKey(tuple[0])),
               Encoding.BigEndianUnicode.GetString(ReadSortKey(tuple[1])), tuple[2]);
        var omittedPos = 0;
        if (lastSort is { } ls)
        {
            int lo = 0, hi = omitted.Length;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (SparseReportHydrator.CompareCaseKeys(omitted[mid].SortKey, ls) <= 0) lo = mid + 1;
                else hi = mid;
            }
            omittedPos = lo;
        }

        var args = FilterArguments(request).ToList();
        args.Add(("$report", request.ReportId.Value));
        var filter = WordFilter(request);
        var words = new ReviewWordIdentity(inputs.Cases.Select(item => (item.Word, item.WritingSystemId)));
        var total = (long)inputs.Cases.Select(item => words.Of(item.Word, item.WritingSystemId))
            .Distinct(StringComparer.Ordinal).Count();
        var matching = (long)Spellings(connection, transaction,
                "SELECT c.Word,c.WritingSystemId FROM ReviewReportCases c WHERE c.ReportId=$report" + filter, args)
            .Concat(omitted.Select(item => (inputs.Cases[item.Index].Word, inputs.Cases[item.Index].WritingSystemId)))
            .Select(item => words.Of(item.Item1, item.Item2)).Distinct(StringComparer.Ordinal).Count();

        // One word more than the page holds is read, to see where the last one ends.
        var prefetchWords = new HashSet<string>(StringComparer.Ordinal);
        var prefetched = new HashSet<string>(StringComparer.Ordinal);
        for (var i = omittedPos; i < omitted.Length; i++)
        {
            var planned = inputs.Cases[omitted[i].Index];
            prefetched.Add(words.Of(planned.Word, planned.WritingSystemId));
            if (prefetched.Count > request.Limit + 1) break;
            prefetchWords.Add(planned.Word);
        }
        var evidence = SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header, prefetchWords);

        args.Add(("$word", tuple is null ? null : ReadSortKey(tuple[0])));
        args.Add(("$ws", tuple is null ? null : ReadSortKey(tuple[1])));
        args.Add(("$case", tuple?[2]));
        var sql = "SELECT c.CaseKey,c.WordKey,c.Word,c.WritingSystemId,c.FactsJson,c.WordSort,c.WritingSystemSort FROM ReviewReportCases c " +
            "WHERE c.ReportId=$report" + filter + " AND ($case IS NULL OR (c.WordSort,c.WritingSystemSort,c.CaseKey) > ($word,$ws,$case)) " +
            "ORDER BY c.WordSort,c.WritingSystemSort,c.CaseKey;";
        using var command = PageCommand(connection, transaction, sql, args.ToArray());
        using var reader = command.ExecuteReader();
        var buf = new ReviewPageBuffer(request.Limit);
        IEnumerable<(ReviewWordRow, string)> Cases()
        {
            var dbHasRow = reader.Read();
            while (dbHasRow || omittedPos < omitted.Length)
            {
                bool takeDb;
                if (!dbHasRow) takeDb = false;
                else if (omittedPos >= omitted.Length) takeDb = true;
                else
                {
                    var dbKey = (SparseReportHydrator.NormalizeSortText(reader.GetString(2)),
                        reader.IsDBNull(3) ? "" : reader.GetString(3), reader.GetString(0));
                    takeDb = SparseReportHydrator.CompareCaseKeys(dbKey, omitted[omittedPos].SortKey) <= 0;
                }
                if (takeDb)
                {
                    yield return (ReadWordRow(connection, transaction, request.ProjectKey, request.ReportId, reader),
                        RowAnchor(reader));
                    dbHasRow = reader.Read();
                    continue;
                }
                var item = omitted[omittedPos++];
                var planned = inputs.Cases[item.Index];
                evidence.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                var sk = item.SortKey;
                yield return (SparseReportHydrator.BuildWordRow(request.ProjectKey, request.ReportId, planned, bw, aw),
                    JsonSerializer.Serialize(new[] {
                        Convert.ToBase64String(Encoding.BigEndianUnicode.GetBytes(sk.WordSort)),
                        Convert.ToBase64String(Encoding.BigEndianUnicode.GetBytes(sk.WsSort)),
                        planned.CaseKey }));
            }
        }
        var anchor = AddWords(buf, Cases(), words);
        var next = buf.More ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor!, null, null)) : null;
        return new ReviewPage(request.Section, digest, "words", total, matching, buf.Items.Count, request.Limit, next,
            buf.Partial ? ListAvailability.Partial : ListAvailability.Complete, buf.Items);
    }

    private static string RowAnchor(SqliteDataReader reader) => JsonSerializer.Serialize(new[] {
        Convert.ToBase64String(reader.GetFieldValue<byte[]>(5)), Convert.ToBase64String(reader.GetFieldValue<byte[]>(6)),
        reader.GetString(0) });

    private static ReviewWordRow ReadWordRow(SqliteConnection connection, SqliteTransaction transaction,
        string project, ReviewReportId report, SqliteDataReader reader)
    {
        var key = reader.GetString(0);
        var word = reader.GetString(2);
        var ws = reader.IsDBNull(3) ? null : reader.GetString(3);
        var facts = JsonSerializer.Deserialize<CaseIndexFacts>(reader.GetString(4), ReviewJson.Options)
            ?? throw new InvalidDataException("Invalid case index.");
        var (memberships, expectations, sets) = MembershipSummary(connection, transaction, report.Value, key, facts.ExpectationsAvailable);
        var link = facts.ReadingsAvailable ? ChildLink(project, report, key, "readings") : null;
        var (beforeReadings, afterReadings) = ReadingTotals(connection, transaction, report.Value, key,
            facts.ReadingsAvailable, facts.BeforeReadings, facts.AfterReadings);
        var causes = CaseCauses(connection, transaction, report.Value, key, facts);
        var links = new List<ReadTarget>();
        if (link is not null) links.Add(link);
        if (memberships > 0) links.Add(ChildLink(project, report, key, "memberships"));
        if (facts.ExpectationsAvailable) links.Add(ChildLink(project, report, key, "expectations"));
        if (facts.SourcesAvailable) links.Add(ChildLink(project, report, key, "sources"));
        return new ReviewWordRow(key, reader.GetString(1), word, ws,
            SideFacts(facts.Before, link, beforeReadings, facts.BeforeCounts),
            SideFacts(facts.After, link, afterReadings, facts.AfterCounts),
            facts.Flags, causes, sets, memberships, expectations,
            new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed, links);
    }

    private ReviewPage ReadTokens(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewPageRequest request, string digest, string? last)
    {
        var args = FilterArguments(request).ToList();
        args.Add(("$report", request.ReportId.Value));
        const string source = " FROM ReviewReportMemberships m JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey " +
            "WHERE m.ReportId=$report AND m.Role='sampled-tokens'";
        var filter = WordFilter(request);
        if (request.Set is not null) filter += " AND m.SetId IN (SELECT value FROM json_each($set))";
        var total = Count(connection, transaction, "SELECT COUNT(*)" + source, args);
        var matching = Count(connection, transaction, "SELECT COUNT(*)" + source + filter, args);
        var tuple = last is null ? null : ReadTuple(last, 3);
        var lastWeight = tuple is null ? 0 : long.Parse(tuple[0], CultureInfo.InvariantCulture);
        var lastCase = tuple?[1];
        if (tuple is not null && (!int.TryParse(tuple[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) || ordinal < 0))
            throw new ReviewCursorInvalidException();
        var lastOrdinal = tuple is null ? -1 : int.Parse(tuple[2], CultureInfo.InvariantCulture);

        var omitted = Array.Empty<(long NegWeight, ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
        if (header.IsDeltaIndexed)
        {
            var inputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException();
            var materialKeys = SparseReportHydrator.ReadMaterialCaseKeys(connection, transaction, request.ReportId.Value);
            var setFilter = SparseReportHydrator.ParseSetSelector(request.Set);
            var allOmitted = new List<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
            foreach (var c in inputs.Cases)
            {
                if (materialKeys.Contains(c.CaseKey)) continue;
                for (var i = 0; i < c.Memberships.Count; i++)
                    if (c.Memberships[i].Role == "sampled-tokens")
                        allOmitted.Add((c, i, c.Memberships[i]));
            }
            total += allOmitted.Count;
            if (SparseReportHydrator.CanUseOmittedMembershipPage(request) && allOmitted.Count > 0)
            {
                var (parsedMap, hasUnpartitioned) = SparseReportHydrator.NeedsParsedCheckForOmitted(request)
                    ? SparseReportHydrator.LoadParsedMap(_database, connection, transaction, header)
                    : (null, false);
                if (SparseReportHydrator.NeedsParsedCheckForOmitted(request) && parsedMap is null)
                    throw new ReviewDetailUnavailableException();
                var weights = new Dictionary<string, long>(StringComparer.Ordinal);
                var filtered = new List<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
                List<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>? pendingAssertions = null;
                foreach (var item in allOmitted)
                {
                    if (setFilter is not null && !setFilter.Contains(item.Member.SetId)) continue;
                    if (parsedMap is not null)
                    {
                        var isParsed = SparseReportHydrator.TryLookupParsed(parsedMap, hasUnpartitioned, item.Planned.WritingSystemId, item.Planned.Word, out var found) && found;
                        if (!SparseReportHydrator.MatchesOmittedCase(request, isParsed))
                        {
                            if (request.Filter == "review" && isParsed &&
                                SparseReportHydrator.HasEligibleReadingAssertion(item.Planned) &&
                                SparseReportHydrator.MatchesOmittedCase(request, isParsed: true, hasMissingExpectation: true))
                                (pendingAssertions ??= []).Add(item);
                            continue;
                        }
                    }
                    filtered.Add(item);
                    weights[item.Planned.CaseKey] = weights.GetValueOrDefault(item.Planned.CaseKey) + item.Member.Weight;
                }
                if (pendingAssertions is { Count: > 0 })
                {
                    var missing = SparseReportHydrator.FindMissingExpectationCases(
                        _database, connection, transaction, header, pendingAssertions.ConvertAll(p => p.Planned));
                    foreach (var item in pendingAssertions)
                    {
                        if (!missing.Contains(item.Planned.CaseKey)) continue;
                        filtered.Add(item);
                        weights[item.Planned.CaseKey] = weights.GetValueOrDefault(item.Planned.CaseKey) + item.Member.Weight;
                    }
                }
                matching += filtered.Count;
                omitted = filtered
                    .Select(item => (-weights[item.Planned.CaseKey], item.Planned, item.Ordinal, item.Member))
                    .OrderBy(item => item.Item1)
                    .ThenBy(item => item.Planned.CaseKey, StringComparer.Ordinal)
                    .ThenBy(item => item.Ordinal)
                    .ToArray();
            }
        }
        var omittedPos = 0;
        if (lastCase is not null)
        {
            while (omittedPos < omitted.Length &&
                CompareTokenOrder(omitted[omittedPos].NegWeight, omitted[omittedPos].Planned.CaseKey, omitted[omittedPos].Ordinal,
                    lastWeight, lastCase, lastOrdinal) <= 0)
                omittedPos++;
        }
        var prefetch = omitted.Skip(omittedPos).Take(request.Limit).Select(item => item.Planned.Word)
            .ToHashSet(StringComparer.Ordinal);
        var evidence = prefetch.Count == 0 ? null
            : SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header, prefetch);

        args.Add(("$weight", lastWeight));
        args.Add(("$case", lastCase));
        args.Add(("$ordinal", lastOrdinal));
        args.Add(("$limit", request.Limit + 1));
        using var command = PageCommand(connection, transaction, SampledPositionQuery(filter, request.Set is not null), args.ToArray());
        using var reader = command.ExecuteReader();
        var dbHasRow = reader.Read();
        var items = new List<ReviewRow>();
        string? anchor = null;
        var more = false;
        var bytes = 16 * 1024;
        var partial = false;
        while (dbHasRow || omittedPos < omitted.Length)
        {
            if (items.Count == request.Limit) { more = true; break; }
            bool takeDb;
            if (!dbHasRow) takeDb = false;
            else if (omittedPos >= omitted.Length) takeDb = true;
            else takeDb = CompareTokenOrder(-reader.GetInt64(5), reader.GetString(0), reader.GetInt32(1),
                omitted[omittedPos].NegWeight, omitted[omittedPos].Planned.CaseKey, omitted[omittedPos].Ordinal) <= 0;
            ReviewRow row;
            long nextNegWeight;
            string nextKey;
            int nextOrdinal;
            if (takeDb)
            {
                var member = JsonSerializer.Deserialize<ReviewMembership>(reader.GetString(2), ReviewJson.Options) ?? throw new InvalidDataException("Invalid membership index.");
                var facts = JsonSerializer.Deserialize<CaseIndexFacts>(reader.GetString(4), ReviewJson.Options) ?? throw new InvalidDataException("Invalid case index.");
                nextKey = reader.GetString(0);
                nextOrdinal = reader.GetInt32(1);
                nextNegWeight = -reader.GetInt64(5);
                var link = facts.ReadingsAvailable ? ChildLink(request.ProjectKey, request.ReportId, nextKey, "readings") : null;
                var (beforeReadings, afterReadings) = ReadingTotals(connection, transaction, request.ReportId.Value, nextKey, facts.ReadingsAvailable);
                row = new TokenRow(member.CaseId, reader.GetString(3), member.OccurrenceId ?? member.CaseId,
                    member.Weight, member.SourceLocator ?? "", SideFacts(facts.Before, link, beforeReadings, facts.BeforeCounts),
                    SideFacts(facts.After, link, afterReadings, facts.AfterCounts), link is null ? [] : [link]);
            }
            else
            {
                var (negWeight, planned, memberOrdinal, member) = omitted[omittedPos];
                nextNegWeight = negWeight;
                nextKey = planned.CaseKey;
                nextOrdinal = memberOrdinal;
                evidence!.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                var wordRow = SparseReportHydrator.BuildWordRow(request.ProjectKey, request.ReportId, planned, bw, aw);
                var link = wordRow.Links.FirstOrDefault(l => l.Name == "readings");
                row = new TokenRow(member.CaseId, planned.WordKey, member.OccurrenceId ?? member.CaseId,
                    member.Weight, member.SourceLocator ?? "", wordRow.Before, wordRow.After, link is null ? [] : [link]);
            }
            var size = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(row, ReviewJson.Options).Length;
            if (items.Count > 0 && bytes + size > PageBytes) { more = true; break; }
            if (bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                partial = true;
            }
            bytes += size;
            items.Add(row);
            anchor = JsonSerializer.Serialize(new[] { nextNegWeight.ToString(CultureInfo.InvariantCulture), nextKey, nextOrdinal.ToString(CultureInfo.InvariantCulture) });
            if (takeDb) dbHasRow = reader.Read();
            else omittedPos++;
        }
        var next = more ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor!, null, null)) : null;
        return new ReviewPage(request.Section, digest, "positions", total, matching, items.Count, request.Limit, next,
            partial ? ListAvailability.Partial : ListAvailability.Complete, items);
    }

    internal static string SampledPositionQuery(string filter, bool selectedSet)
    {
        var weights = "WITH weights AS MATERIALIZED (SELECT CaseKey,SUM(json_extract(FactsJson,'$.weight')) AS Weight " +
            "FROM ReviewReportMemberships WHERE ReportId=$report AND Role='sampled-tokens'" +
            (selectedSet ? " AND SetId IN (SELECT value FROM json_each($set))" : "") + " GROUP BY CaseKey) ";
        var source = " FROM ReviewReportMemberships m JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey " +
            "JOIN weights w ON w.CaseKey=m.CaseKey WHERE m.ReportId=$report AND m.Role='sampled-tokens'";
        return weights + "SELECT m.CaseKey,m.Ordinal,m.FactsJson,c.WordKey,c.FactsJson,w.Weight" + source + filter +
            " AND ($case IS NULL OR -w.Weight>$weight OR (-w.Weight=$weight AND (m.CaseKey,m.Ordinal)>($case,$ordinal))) ORDER BY -w.Weight,m.CaseKey,m.Ordinal LIMIT $limit;";
    }

    private ReviewPage ReadControlMemberships(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewPageRequest request, string digest, string? last)
    {
        var args = FilterArguments(request).ToList();
        args.Add(("$report", request.ReportId.Value));
        var isControls = request.Section == "controls";
        var roles = isControls ? "m.Role IN ('reference','regression')" : "m.Role='negative'";
        var source = " FROM ReviewReportMemberships m JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey " +
            "WHERE m.ReportId=$report AND " + roles;
        var filter = WordFilter(request);
        if (request.Set is not null) filter += " AND m.SetId IN (SELECT value FROM json_each($set))";
        var total = Count(connection, transaction, "SELECT COUNT(*)" + source, args);
        var matching = Count(connection, transaction, "SELECT COUNT(*)" + source + filter, args);
        var tuple = last is null ? null : ReadTuple(last, 2);
        if (tuple is not null && (!int.TryParse(tuple[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) || ordinal < 0))
            throw new ReviewCursorInvalidException();
        var lastCase = tuple?[0];
        var lastOrdinal = tuple is null ? -1 : int.Parse(tuple[1], CultureInfo.InvariantCulture);

        var omitted = Array.Empty<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
        if (header.IsDeltaIndexed)
        {
            var inputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException();
            var materialKeys = SparseReportHydrator.ReadMaterialCaseKeys(connection, transaction, request.ReportId.Value);
            var setFilter = SparseReportHydrator.ParseSetSelector(request.Set);
            var allOmitted = new List<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
            foreach (var c in inputs.Cases)
            {
                if (materialKeys.Contains(c.CaseKey)) continue;
                for (var i = 0; i < c.Memberships.Count; i++)
                {
                    var role = c.Memberships[i].Role;
                    if (isControls ? role is "reference" or "regression" : role == "negative")
                        allOmitted.Add((c, i, c.Memberships[i]));
                }
            }
            total += allOmitted.Count;
            if (SparseReportHydrator.CanUseOmittedMembershipPage(request) && allOmitted.Count > 0)
            {
                var (parsedMap, hasUnpartitioned) = SparseReportHydrator.NeedsParsedCheckForOmitted(request)
                    ? SparseReportHydrator.LoadParsedMap(_database, connection, transaction, header)
                    : (null, false);
                if (SparseReportHydrator.NeedsParsedCheckForOmitted(request) && parsedMap is null)
                    throw new ReviewDetailUnavailableException();
                var filtered = new List<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>();
                List<(ReviewPlannedCase Planned, int Ordinal, ReviewMembership Member)>? pendingAssertions = null;
                foreach (var item in allOmitted)
                {
                    if (setFilter is not null && !setFilter.Contains(item.Member.SetId)) continue;
                    if (parsedMap is not null)
                    {
                        var isParsed = SparseReportHydrator.TryLookupParsed(parsedMap, hasUnpartitioned, item.Planned.WritingSystemId, item.Planned.Word, out var found) && found;
                        if (!SparseReportHydrator.MatchesOmittedCase(request, isParsed))
                        {
                            if (request.Filter == "review" && isParsed &&
                                SparseReportHydrator.HasEligibleReadingAssertion(item.Planned) &&
                                SparseReportHydrator.MatchesOmittedCase(request, isParsed: true, hasMissingExpectation: true))
                                (pendingAssertions ??= []).Add(item);
                            continue;
                        }
                    }
                    filtered.Add(item);
                }
                if (pendingAssertions is { Count: > 0 })
                {
                    var missing = SparseReportHydrator.FindMissingExpectationCases(
                        _database, connection, transaction, header, pendingAssertions.ConvertAll(p => p.Planned));
                    foreach (var item in pendingAssertions)
                        if (missing.Contains(item.Planned.CaseKey))
                            filtered.Add(item);
                }
                filtered.Sort((a, b) => CompareCaseOrdinal(a.Planned.CaseKey, a.Ordinal, b.Planned.CaseKey, b.Ordinal));
                omitted = filtered.ToArray();
                matching += omitted.Length;
            }
        }
        var omittedPos = 0;
        if (lastCase is not null)
        {
            while (omittedPos < omitted.Length &&
                CompareCaseOrdinal(omitted[omittedPos].Planned.CaseKey, omitted[omittedPos].Ordinal, lastCase, lastOrdinal) <= 0)
                omittedPos++;
        }
        var prefetch = omitted.Skip(omittedPos).Take(request.Limit).Select(item => item.Planned.Word)
            .ToHashSet(StringComparer.Ordinal);
        var evidence = prefetch.Count == 0 ? null
            : SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header, prefetch);

        args.Add(("$case", lastCase));
        args.Add(("$ordinal", lastOrdinal));
        args.Add(("$limit", request.Limit + 1));
        using var command = PageCommand(connection, transaction, "SELECT m.CaseKey,m.Ordinal,m.FactsJson,c.WordKey,c.Word,c.WritingSystemId,c.FactsJson" +
            source + filter + " AND ($case IS NULL OR (m.CaseKey,m.Ordinal)>($case,$ordinal)) ORDER BY m.CaseKey,m.Ordinal LIMIT $limit;", args.ToArray());
        using var reader = command.ExecuteReader();
        var dbHasRow = reader.Read();
        var items = new List<ReviewRow>();
        string? anchor = null;
        var more = false;
        var bytes = 16 * 1024;
        var partial = false;
        while (dbHasRow || omittedPos < omitted.Length)
        {
            if (items.Count == request.Limit) { more = true; break; }
            bool takeDb;
            if (!dbHasRow) takeDb = false;
            else if (omittedPos >= omitted.Length) takeDb = true;
            else takeDb = CompareCaseOrdinal(reader.GetString(0), reader.GetInt32(1),
                omitted[omittedPos].Planned.CaseKey, omitted[omittedPos].Ordinal) <= 0;
            ReviewRow row;
            string nextKey;
            int nextOrdinal;
            if (takeDb)
            {
                nextKey = reader.GetString(0);
                nextOrdinal = reader.GetInt32(1);
                var member = JsonSerializer.Deserialize<ReviewMembership>(reader.GetString(2), ReviewJson.Options) ?? throw new InvalidDataException("Invalid membership index.");
                var facts = JsonSerializer.Deserialize<CaseIndexFacts>(reader.GetString(6), ReviewJson.Options) ?? throw new InvalidDataException("Invalid case index.");
                var readingLink = facts.ReadingsAvailable ? ChildLink(request.ProjectKey, request.ReportId, nextKey, "readings") : null;
                var memberLink = ChildLink(request.ProjectKey, request.ReportId, nextKey, "memberships/" + nextOrdinal.ToString(CultureInfo.InvariantCulture));
                var (beforeReadings, afterReadings) = ReadingTotals(connection, transaction, request.ReportId.Value, nextKey, facts.ReadingsAvailable);
                var causes = CaseCauses(connection, transaction, request.ReportId.Value, nextKey, facts);
                row = new ReviewWordRow(nextKey, reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    SideFacts(facts.Before, readingLink, beforeReadings, facts.BeforeCounts), SideFacts(facts.After, readingLink, afterReadings, facts.AfterCounts),
                    facts.Flags, causes, [member.SetId], 1, member.ExpectationIds.Distinct(StringComparer.Ordinal).LongCount(),
                    new WorkChange(null, 0, "", WorkComparison.NotComparable, ["not-measured"]), Attribution.NotAttributed,
                    readingLink is null ? [memberLink] : [memberLink, readingLink]);
            }
            else
            {
                var (planned, memberOrdinal, member) = omitted[omittedPos];
                nextKey = planned.CaseKey;
                nextOrdinal = memberOrdinal;
                evidence!.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                var wordRow = SparseReportHydrator.BuildWordRow(request.ProjectKey, request.ReportId, planned, bw, aw);
                var readingLink = wordRow.Links.FirstOrDefault(l => l.Name == "readings");
                var memberLink = ChildLink(request.ProjectKey, request.ReportId, nextKey, "memberships/" + memberOrdinal.ToString(CultureInfo.InvariantCulture));
                row = wordRow with
                {
                    SetIds = [member.SetId],
                    MembershipsTotal = 1,
                    ExpectationsTotal = member.ExpectationIds.Distinct(StringComparer.Ordinal).LongCount(),
                    Links = readingLink is null ? [memberLink] : [memberLink, readingLink],
                };
            }
            var size = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(row, ReviewJson.Options).Length;
            if (items.Count > 0 && bytes + size > PageBytes) { more = true; break; }
            if (bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                partial = true;
            }
            bytes += size;
            items.Add(row);
            anchor = JsonSerializer.Serialize(new[] { nextKey, nextOrdinal.ToString(CultureInfo.InvariantCulture) });
            if (takeDb) dbHasRow = reader.Read();
            else omittedPos++;
        }
        var next = more ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor!, null, null)) : null;
        return new ReviewPage(request.Section, digest, "memberships", total, matching, items.Count, request.Limit, next,
            partial ? ListAvailability.Partial : ListAvailability.Complete, items);
    }

    private ReviewPage ReadCells(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewPageRequest request, string digest, string? last)
    {
        if (header.IsDeltaIndexed)
        {
            var inputs = SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
                ?? throw new ReviewDetailUnavailableException();
            var materialKeys = SparseReportHydrator.ReadMaterialCaseKeys(connection, transaction, request.ReportId.Value);
            var omittedVariants = inputs.Cases
                .Where(c => !materialKeys.Contains(c.CaseKey))
                .SelectMany(c => c.Memberships.Where(m => m.Role == "paradigm-cells" && m.CellId is not null).Select(m => (c, m)))
                .ToArray();
            if (omittedVariants.Length > 0)
                return ReadMergedCells(connection, transaction, header, request, digest, last, omittedVariants);
        }
        const string query = """
            WITH variants AS (
              SELECT m.SetId, m.CellId AS CellId, m.FactsJson,
                CASE WHEN $flag IS NULL OR EXISTS (SELECT 1 FROM json_each(c.FactsJson,'$.flags') f WHERE f.value=$flag) THEN 1 ELSE 0 END AS FlagHit,
                CASE WHEN EXISTS (SELECT 1 FROM json_each(m.FactsJson,'$.expectationIds') e
                       JOIN json_each(c.FactsJson,'$.before.matchedExpectationIds') a ON e.value=a.value) THEN 1
                     WHEN json_array_length(m.FactsJson,'$.expectationIds')>0
                       AND json_extract(c.FactsJson,'$.before.completion')='complete'
                       AND NOT EXISTS (SELECT 1 FROM json_each(m.FactsJson,'$.expectationIds') e
                         WHERE e.value NOT IN (SELECT value FROM json_each(c.FactsJson,'$.before.missingExpectationIds'))) THEN 0 END AS BeforeValue,
                CASE WHEN EXISTS (SELECT 1 FROM json_each(m.FactsJson,'$.expectationIds') e
                       JOIN json_each(c.FactsJson,'$.after.matchedExpectationIds') a ON e.value=a.value) THEN 1
                     WHEN json_array_length(m.FactsJson,'$.expectationIds')>0
                       AND json_extract(c.FactsJson,'$.after.completion')='complete'
                       AND NOT EXISTS (SELECT 1 FROM json_each(m.FactsJson,'$.expectationIds') e
                         WHERE e.value NOT IN (SELECT value FROM json_each(c.FactsJson,'$.after.missingExpectationIds'))) THEN 0 END AS AfterValue
              FROM ReviewReportMemberships m JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey
              WHERE m.ReportId=$report AND m.Role='paradigm-cells' AND m.CellId IS NOT NULL
            ), cells AS (
              SELECT SetId,CellId,MIN(FactsJson) AS FactsJson,COUNT(*) AS VariantCount,MAX(FlagHit) AS FlagHit,
                CASE WHEN MAX(BeforeValue)=1 THEN 1 WHEN COUNT(BeforeValue)=COUNT(*) THEN 0 END AS BeforeValue,
                CASE WHEN MAX(AfterValue)=1 THEN 1 WHEN COUNT(AfterValue)=COUNT(*) THEN 0 END AS AfterValue
              FROM variants GROUP BY SetId,CellId
            )
            """;
        var flag = request.Flag is null ? null : JsonSerializer.SerializeToElement(request.Flag.Value, ReviewJson.Options).GetString();
        var args = new List<(string, object?)> { ("$report", request.ReportId.Value), ("$flag", flag) };
        var total = Count(connection, transaction, query + " SELECT COUNT(*) FROM cells", args);
        var conditions = new List<string>();
        if (request.Set is not null)
        {
            conditions.Add("SetId IN (SELECT value FROM json_each($set))");
            args.Add(("$set", SelectorValues(request.Set)));
        }
        if (request.Flag is not null) conditions.Add("FlagHit=1");
        if (request.Filter == "changed") conditions.Add("BeforeValue IS NOT NULL AND AfterValue IS NOT NULL AND BeforeValue!=AfterValue");
        if (request.Filter == "unchanged") conditions.Add("BeforeValue IS NOT NULL AND AfterValue IS NOT NULL AND BeforeValue=AfterValue");
        if (request.Filter == "review") conditions.Add("AfterValue IS NULL OR AfterValue=0 OR (BeforeValue IS NOT NULL AND BeforeValue!=AfterValue)");
        if (request.Filter == "incomplete") conditions.Add("BeforeValue IS NULL OR AfterValue IS NULL");
        if (request.Outcome is not null)
        {
            var choices = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (choices.Length == 0) throw new ArgumentException("Unknown cell outcome.");
            conditions.Add(string.Join(" OR ", choices.Select(choice => choice switch
            {
                "covered" => "AfterValue=1", "uncovered" => "AfterValue=0", "unknown" => "AfterValue IS NULL",
                "lost" => "BeforeValue=1 AND AfterValue=0",
                _ => throw new ArgumentException("Unknown cell outcome.")
            })));
        }
        var selection = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions.Select(condition => "(" + condition + ")"));
        var matching = Count(connection, transaction, query + " SELECT COUNT(*) FROM cells" + selection, args);
        var tuple = last is null ? null : ReadTuple(last, 2);
        args.Add(("$lastSet", tuple?[0]));
        args.Add(("$lastCell", tuple?[1]));
        args.Add(("$limit", request.Limit + 1));
        using var command = PageCommand(connection, transaction, query + " SELECT SetId,CellId,FactsJson,VariantCount,BeforeValue,AfterValue FROM cells" +
            (selection.Length == 0 ? " WHERE " : selection + " AND ") +
            "($lastSet IS NULL OR (SetId,CellId)>($lastSet,$lastCell)) ORDER BY SetId,CellId LIMIT $limit;", args.ToArray());
        using var reader = command.ExecuteReader();
        var items = new List<ReviewRow>();
        string? anchor = null;
        var more = false;
        var bytes = 16 * 1024;
        var partial = false;
        while (reader.Read())
        {
            if (items.Count == request.Limit) { more = true; break; }
            var member = JsonSerializer.Deserialize<ReviewMembership>(reader.GetString(2), ReviewJson.Options) ?? throw new InvalidDataException("Invalid cell index.");
            var set = reader.GetString(0);
            var cell = reader.GetString(1);
            var link = CellLink(request.ProjectKey, request.ReportId, set, cell);
            ReviewRow row = new CellRow(set, cell, member.LexemeId ?? "", member.Features, reader.GetInt64(3),
                CellState(reader, 4), CellState(reader, 5), [link]);
            var size = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(row, ReviewJson.Options).Length;
            if (items.Count > 0 && bytes + size > PageBytes) { more = true; break; }
            if (bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                partial = true;
            }
            bytes += size;
            items.Add(row);
            anchor = JsonSerializer.Serialize(new[] { set, cell });
        }
        var next = more ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor!, null, null)) : null;
        return new ReviewPage(request.Section, digest, "cells", total, matching, items.Count, request.Limit, next,
            partial ? ListAvailability.Partial : ListAvailability.Complete, items);
    }

    private ReviewPage ReadMergedCells(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, ReviewPageRequest request, string digest, string? last,
        (ReviewPlannedCase Planned, ReviewMembership Member)[] omittedVariants)
    {
        var cells = new Dictionary<(string SetId, string CellId), (ReviewMembership First, string FirstJson, long Count, bool FlagHit,
            bool HasBeforeOne, bool AllBeforeKnown, bool HasAfterOne, bool AllAfterKnown)>();
        void MergeVariant(string setId, string cellId, ReviewMembership member, string memberJson, bool flagHit, CellOutcome before, CellOutcome after)
        {
            var beforeOne = before == CellOutcome.Covered;
            var beforeKnown = before != CellOutcome.Unknown;
            var afterOne = after == CellOutcome.Covered;
            var afterKnown = after != CellOutcome.Unknown;
            var key = (setId, cellId);
            if (!cells.TryGetValue(key, out var existing))
                cells[key] = (member, memberJson, 1, flagHit, beforeOne, beforeKnown, afterOne, afterKnown);
            else
            {
                var pickNew = StringComparer.Ordinal.Compare(memberJson, existing.FirstJson) < 0;
                cells[key] = (pickNew ? member : existing.First, pickNew ? memberJson : existing.FirstJson,
                    existing.Count + 1, existing.FlagHit || flagHit,
                    existing.HasBeforeOne || beforeOne, existing.AllBeforeKnown && beforeKnown,
                    existing.HasAfterOne || afterOne, existing.AllAfterKnown && afterKnown);
            }
        }
        using (var stored = PageCommand(connection, transaction,
            "SELECT m.SetId,m.CellId,m.FactsJson,c.FactsJson FROM ReviewReportMemberships m " +
            "JOIN ReviewReportCases c ON c.ReportId=m.ReportId AND c.CaseKey=m.CaseKey " +
            "WHERE m.ReportId=$report AND m.Role='paradigm-cells' AND m.CellId IS NOT NULL;",
            ("$report", request.ReportId.Value)))
        using (var reader = stored.ExecuteReader())
        {
            while (reader.Read())
            {
                var memberJson = reader.GetString(2);
                var member = JsonSerializer.Deserialize<ReviewMembership>(memberJson, ReviewJson.Options)
                    ?? throw new InvalidDataException("Invalid cell index.");
                var facts = JsonSerializer.Deserialize<CaseIndexFacts>(reader.GetString(3), ReviewJson.Options)
                    ?? throw new InvalidDataException("Invalid case index.");
                var flagHit = request.Flag is null || facts.Flags.Contains(request.Flag.Value);
                MergeVariant(reader.GetString(0), reader.GetString(1), member, memberJson, flagHit,
                    VariantState(member.ExpectationIds, facts.Before), VariantState(member.ExpectationIds, facts.After));
            }
        }
        var words = omittedVariants.Select(v => v.Planned.Word).ToHashSet(StringComparer.Ordinal);
        var evidence = SparseReportHydrator.LoadEvidenceForWords(_database, connection, transaction, header, words);
        var deltas = new Dictionary<string, ReviewCaseDelta?>(StringComparer.Ordinal);
        foreach (var (planned, member) in omittedVariants)
        {
            if (!deltas.TryGetValue(planned.CaseKey, out var delta))
            {
                evidence.TryGetBefore(planned.WritingSystemId, planned.Word, out var bw);
                evidence.TryGetAfter(planned.WritingSystemId, planned.Word, out var aw);
                delta = SparseReportHydrator.ClassifyCase(planned, bw, aw);
                deltas[planned.CaseKey] = delta;
            }
            var before = delta is null ? CellOutcome.Unknown : VariantState(member.ExpectationIds, delta.Before);
            var after = delta is null ? CellOutcome.Unknown : VariantState(member.ExpectationIds, delta.After);
            var memberJson = JsonSerializer.Serialize(member, ReviewJson.Options);
            MergeVariant(member.SetId, member.CellId!, member, memberJson, request.Flag is null, before, after);
        }
        var setFilter = SparseReportHydrator.ParseSetSelector(request.Set);
        string[]? outcomeChoices = null;
        if (request.Outcome is not null)
        {
            outcomeChoices = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (outcomeChoices.Length == 0) throw new ArgumentException("Unknown cell outcome.");
            foreach (var choice in outcomeChoices)
                if (choice is not ("covered" or "uncovered" or "unknown" or "lost"))
                    throw new ArgumentException("Unknown cell outcome.");
        }
        var ordered = cells.OrderBy(p => p.Key.SetId, StringComparer.Ordinal).ThenBy(p => p.Key.CellId, StringComparer.Ordinal).ToArray();
        var total = (long)ordered.Length;
        var matchingList = new List<(string SetId, string CellId, ReviewMembership First, long Count, CellOutcome Before, CellOutcome After)>();
        foreach (var (key, value) in ordered)
        {
            var before = value.HasBeforeOne ? CellOutcome.Covered : value.AllBeforeKnown ? CellOutcome.Uncovered : CellOutcome.Unknown;
            var after = value.HasAfterOne ? CellOutcome.Covered : value.AllAfterKnown ? CellOutcome.Uncovered : CellOutcome.Unknown;
            if (setFilter is not null && !setFilter.Contains(key.SetId)) continue;
            if (request.Flag is not null && !value.FlagHit) continue;
            if (request.Filter == "changed" && !(before != CellOutcome.Unknown && after != CellOutcome.Unknown && before != after)) continue;
            if (request.Filter == "unchanged" && !(before != CellOutcome.Unknown && after != CellOutcome.Unknown && before == after)) continue;
            if (request.Filter == "review" && !(after is CellOutcome.Unknown or CellOutcome.Uncovered || (before != CellOutcome.Unknown && before != after))) continue;
            if (request.Filter == "incomplete" && !(before == CellOutcome.Unknown || after == CellOutcome.Unknown)) continue;
            if (outcomeChoices is not null && !outcomeChoices.Any(choice => choice switch
                {
                    "covered" => after == CellOutcome.Covered,
                    "uncovered" => after == CellOutcome.Uncovered,
                    "unknown" => after == CellOutcome.Unknown,
                    "lost" => before == CellOutcome.Covered && after == CellOutcome.Uncovered,
                    _ => false,
                })) continue;
            matchingList.Add((key.SetId, key.CellId, value.First, value.Count, before, after));
        }
        var tuple = last is null ? null : ReadTuple(last, 2);
        var start = 0;
        if (tuple is not null)
        {
            while (start < matchingList.Count &&
                ComparePair(matchingList[start].SetId, matchingList[start].CellId, tuple[0], tuple[1]) <= 0)
                start++;
        }
        var items = new List<ReviewRow>();
        string? anchor = null;
        var more = false;
        var bytes = 16 * 1024;
        var partial = false;
        for (var i = start; i < matchingList.Count; i++)
        {
            if (items.Count == request.Limit) { more = true; break; }
            var cell = matchingList[i];
            var link = CellLink(request.ProjectKey, request.ReportId, cell.SetId, cell.CellId);
            ReviewRow row = new CellRow(cell.SetId, cell.CellId, cell.First.LexemeId ?? "", cell.First.Features,
                cell.Count, cell.Before, cell.After, [link]);
            var size = JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(row, ReviewJson.Options).Length;
            if (items.Count > 0 && bytes + size > PageBytes) { more = true; break; }
            if (bytes + size > PageBytes)
            {
                row = StubRow(row);
                size = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options).Length;
                if (bytes + size > PageBytes) throw new ReviewDetailUnavailableException("row-over-budget");
                partial = true;
            }
            bytes += size;
            items.Add(row);
            anchor = JsonSerializer.Serialize(new[] { cell.SetId, cell.CellId });
        }
        var next = more ? ReviewReportCursor.Encode(new(1, request.ProjectKey, request.ReportId.Value,
            request.Section, digest, 1, anchor!, null, null)) : null;
        return new ReviewPage(request.Section, digest, "cells", total, matchingList.Count, items.Count, request.Limit, next,
            partial ? ListAvailability.Partial : ListAvailability.Complete, items);
    }

    private static int CompareCaseOrdinal(string caseA, int ordinalA, string caseB, int ordinalB)
    {
        var cmp = StringComparer.Ordinal.Compare(caseA, caseB);
        return cmp != 0 ? cmp : ordinalA.CompareTo(ordinalB);
    }

    private static int CompareTokenOrder(long negWeightA, string caseA, int ordinalA, long negWeightB, string caseB, int ordinalB)
    {
        var cmp = negWeightA.CompareTo(negWeightB);
        if (cmp != 0) return cmp;
        return CompareCaseOrdinal(caseA, ordinalA, caseB, ordinalB);
    }

    private static int ComparePair(string a0, string a1, string b0, string b1)
    {
        var cmp = StringComparer.Ordinal.Compare(a0, b0);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a1, b1);
    }

    private static CellOutcome CellState(SqliteDataReader reader, int column) => reader.IsDBNull(column)
        ? CellOutcome.Unknown : reader.GetInt64(column) == 1 ? CellOutcome.Covered : CellOutcome.Uncovered;

    private static string WordFilter(ReviewPageRequest request)
    {
        var filter = request.Section switch
        {
            "controls" => " AND EXISTS (SELECT 1 FROM ReviewReportMemberships x WHERE x.ReportId=c.ReportId AND x.CaseKey=c.CaseKey AND x.Role IN ('reference','regression'))",
            "negative-controls" => " AND EXISTS (SELECT 1 FROM ReviewReportMemberships x WHERE x.ReportId=c.ReportId AND x.CaseKey=c.CaseKey AND x.Role='negative')",
            "incomplete" => " AND (json_extract(c.FactsJson,'$.before.completion') != 'complete' OR json_extract(c.FactsJson,'$.after.completion') != 'complete')",
            _ => ""
        };
        if (request.Set is not null)
        {
            var role = request.Section == "controls" ? " AND x.Role IN ('reference','regression')" :
                request.Section == "negative-controls" ? " AND x.Role='negative'" : "";
            filter += " AND EXISTS (SELECT 1 FROM ReviewReportMemberships x WHERE x.ReportId=c.ReportId AND x.CaseKey=c.CaseKey AND x.SetId IN (SELECT value FROM json_each($set))" + role + ")";
        }
        if (request.Flag is not null) filter += " AND EXISTS (SELECT 1 FROM json_each(c.FactsJson,'$.flags') f WHERE f.value=$flag)";
        if (request.Filter == "changed") filter += " AND json_extract(c.FactsJson,'$.changed')=1";
        if (request.Filter == "unchanged") filter += " AND json_extract(c.FactsJson,'$.changed')=0";
        if (request.Filter == "review") filter += " AND (json_extract(c.FactsJson,'$.changed')=1 OR json_array_length(c.FactsJson,'$.flags')>0" +
            $" OR EXISTS (SELECT 1 FROM json_each(c.FactsJson,'$.limitations') WHERE value='{ReviewCaseClassifier.ReadingIdentityUnavailable}')" +
            " OR (json_extract(c.FactsJson,'$.after.completion')='complete' AND json_extract(c.FactsJson,'$.after.parsed')=0)" +
            " OR json_array_length(c.FactsJson,'$.after.missingExpectationIds')>0" +
            " OR json_extract(c.FactsJson,'$.before.completion')!='complete' OR json_extract(c.FactsJson,'$.after.completion')!='complete')";
        if (request.Filter == "incomplete") filter += " AND (json_extract(c.FactsJson,'$.before.completion') != 'complete' OR json_extract(c.FactsJson,'$.after.completion') != 'complete')";
        if (request.Outcome is not null)
        {
            var choices = request.Outcome.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (choices.Length == 0) throw new ArgumentException("Unknown outcome filter.");
            var predicates = choices.Select(choice => choice switch
            {
                "no-parse" => "(json_extract(c.FactsJson,'$.after.completion')='complete' AND json_extract(c.FactsJson,'$.after.parsed')=0)",
                "new-no-parse" => "json_extract(c.FactsJson,'$.newNoParse')=1",
                "approved-reading-lost" => "json_extract(c.FactsJson,'$.newApprovedLoss')=1",
                "reference-reading-lost" => "EXISTS (SELECT 1 FROM ReviewReportEvents e WHERE e.ReportId=c.ReportId AND e.CaseKey=c.CaseKey AND json_extract(e.FactsJson,'$.referenceConfirmed')=1" +
                    (request.Set is null ? "" : " AND EXISTS (SELECT 1 FROM ReviewReportMemberships m, json_each(m.FactsJson,'$.expectationIds') mi, json_each(e.FactsJson,'$.assertionIds') ei WHERE m.ReportId=c.ReportId AND m.CaseKey=c.CaseKey AND m.SetId IN (SELECT value FROM json_each($set)) AND m.Role IN ('reference','regression') AND mi.value=ei.value)") + ")",
                "negative-now-parsing" => "json_extract(c.FactsJson,'$.newlyAcceptedNegative')=1",
                "parsed" => "json_extract(c.FactsJson,'$.after.parsed')=1",
                "unknown" => "json_extract(c.FactsJson,'$.after.parsed') IS NULL",
                "incomplete" => "(json_extract(c.FactsJson,'$.before.completion')!='complete' OR json_extract(c.FactsJson,'$.after.completion')!='complete')",
                "incomplete/not-measured" => "(json_extract(c.FactsJson,'$.before.completion')='not-measured' OR json_extract(c.FactsJson,'$.after.completion')='not-measured')",
                "incomplete/work-limit" => StopReason("work-limit"),
                "incomplete/time-limit" => StopReason("time-limit"),
                "incomplete/invalid-evidence" => StopReason("invalid-evidence"),
                _ => throw new ArgumentException("Unknown outcome filter.")
            });
            filter += " AND (" + string.Join(" OR ", predicates) + ")";
        }
        return filter;
    }

    private static string StopReason(string reason) =>
        "(EXISTS (SELECT 1 FROM json_each(c.FactsJson,'$.before.stopReasons') WHERE value='" + reason + "') OR " +
        "EXISTS (SELECT 1 FROM json_each(c.FactsJson,'$.after.stopReasons') WHERE value='" + reason + "'))";

    private static IEnumerable<(string, object?)> FilterArguments(ReviewPageRequest request)
    {
        if (request.Set is not null) yield return ("$set", SelectorValues(request.Set));
        if (request.Flag is { } flag) yield return ("$flag", JsonSerializer.SerializeToElement(flag, ReviewJson.Options).GetString());
    }

    private static string SelectorValues(string value)
    {
        var values = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length == 0) throw new ArgumentException("A selector requires at least one value.");
        return JsonSerializer.Serialize(values);
    }

    private static (long Memberships, long Expectations, string[] Sets) MembershipSummary(SqliteConnection connection,
        SqliteTransaction transaction, string report, string key, bool expectationsAvailable)
    {
        using var count = PageCommand(connection, transaction,
            "SELECT COUNT(*) FROM ReviewReportMemberships WHERE ReportId=$report AND CaseKey=$case;",
            ("$report", report), ("$case", key));
        using var reader = count.ExecuteReader();
        reader.Read();
        var memberships = reader.GetInt64(0);
        using var expected = PageCommand(connection, transaction, expectationsAvailable
            ? "SELECT COUNT(DISTINCT json_extract(FactsJson,'$.id')) FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND json_extract(FactsJson,'$.kind')='expectation';"
            : "SELECT COUNT(DISTINCT j.value) FROM ReviewReportMemberships m, json_each(m.FactsJson,'$.expectationIds') j WHERE m.ReportId=$report AND m.CaseKey=$case;",
            ("$report", report), ("$case", key));
        var expectations = (long)expected.ExecuteScalar()!;
        using var sets = PageCommand(connection, transaction,
            "SELECT DISTINCT SetId FROM ReviewReportMemberships WHERE ReportId=$report AND CaseKey=$case ORDER BY SetId LIMIT 1000;",
            ("$report", report), ("$case", key));
        using var setReader = sets.ExecuteReader();
        var ids = new List<string>();
        while (setReader.Read()) ids.Add(setReader.GetString(0));
        return (memberships, expectations, ids.ToArray());
    }

    private static ReviewRow StubRow(ReviewRow row) => row switch
    {
        ReviewWordRow word => word with
        {
            Word = Clip(word.Word), Causes = [], SetIds = [],
            OtherCases = word.OtherCases?.Where(item => item.FlagIds.Count > 0).ToArray(),
        },
        TokenRow token => token with { SourceLocator = Clip(token.SourceLocator) },
        CellRow cell => cell with { Features = [] },
        DiagnosticRow warning => warning with { SubjectIds = [], Description = Clip(warning.Description) },
        FindingRow finding => finding with { Group = Clip(finding.Group), Tier = Clip(finding.Tier) },
        EffectRow effect => effect with { Summary = Clip(effect.Summary) },
        EvidenceRow evidence => evidence with { Limitations = [] },
        ReadingRow reading => reading with { Morphs = [], ExpectationIds = [], SourceRefs = [], Signature = null },
        ExpectationRow expectation => expectation with { SourceRefs = [] },
        SourceRow source => source with { Excerpt = source.Excerpt is null ? null : Clip(source.Excerpt), ExcerptComplete = false },
        SetRow set => set with { Name = Clip(set.Name), Links = [] },
        _ => throw new InvalidDataException("Unknown review row.")
    };

    private static string Clip(string value)
    {
        if (value.Length <= 1024) return value;
        var length = char.IsHighSurrogate(value[1023]) ? 1023 : 1024;
        return value[..length];
    }

    private static string Excerpt(string value) => value.Length > 1024 ? Clip(value) + " [excerpt]" : value;

    private static WordSide SideFacts(ReviewCaseSideFacts facts, ReadTarget? link, long? readings, SideTotals? totals) =>
        new(facts.Completion, facts.StopReasons, readings, totals?.ApprovedMatched, totals?.ApprovedMissing,
            totals?.ApprovedUnknown, totals?.ReferenceMatched, totals?.ReferenceMissing, totals?.ReferenceUnknown, null, link) { StopDetails = facts.StopDetails };

    private static (long? Before, long? After) ReadingTotals(SqliteConnection connection, SqliteTransaction transaction,
        string report, string key, bool available, int? beforeReadings = null, int? afterReadings = null)
    {
        if (!available) return (null, null);
        if (beforeReadings is { } b && afterReadings is { } a) return (b, a);
        using var command = PageCommand(connection, transaction,
            "SELECT COALESCE(SUM(CASE WHEN json_extract(FactsJson,'$.side')='before' THEN 1 ELSE 0 END),0)," +
            "COALESCE(SUM(CASE WHEN json_extract(FactsJson,'$.side')='after' THEN 1 ELSE 0 END),0) " +
            "FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND json_extract(FactsJson,'$.kind')='reading';",
            ("$report", report), ("$case", key));
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static IReadOnlyList<string> CaseCauses(SqliteConnection connection, SqliteTransaction transaction,
        string report, string key, CaseIndexFacts facts)
    {
        var causes = new List<string>();
        if (facts.NewNoParse) causes.Add("no-parse");
        if (facts.NewApprovedLoss) causes.Add("approved-reading-lost");
        using var command = PageCommand(connection, transaction,
            "SELECT 1 FROM ReviewReportEvents WHERE ReportId=$report AND CaseKey=$case AND json_extract(FactsJson,'$.referenceConfirmed')=1 LIMIT 1;",
            ("$report", report), ("$case", key));
        if (command.ExecuteScalar() is not null) causes.Add("reference-reading-lost");
        if (facts.NewlyAcceptedNegative) causes.Add("negative-now-parsing");
        foreach (var reason in facts.Before.StopReasons.Concat(facts.After.StopReasons).Distinct(StringComparer.Ordinal))
            causes.Add("incomplete/" + reason);
        if ((facts.Before.Completion != Completion.Complete || facts.After.Completion != Completion.Complete) &&
            facts.Before.StopReasons.Count == 0 && facts.After.StopReasons.Count == 0) causes.Add("incomplete/not-measured");
        return causes;
    }
    private static ReadTarget CellLink(string project, ReviewReportId report, string set, string cell) =>
        new(TargetKind.Resource, "variants", $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report.Value)}/sets/{Uri.EscapeDataString(set)}/cells/{Uri.EscapeDataString(cell)}/variants", null, null);
    private static ReadTarget ChildLink(string project, ReviewReportId report, string key, string kind) =>
        new(TargetKind.Resource, kind, $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report.Value)}/cases/{Uri.EscapeDataString(key)}/{kind}", null, null);
    /// <summary>Streams every stopped case of a report in case-key then side order, one row at a time, never loading the list.</summary>
    public IEnumerable<TrialStoppedWord> StreamStoppedCases(string projectKey, ReviewReportId report)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireDetail(connection, transaction, projectKey, report);
        using var command = PageCommand(connection, transaction,
            "SELECT CaseKey,Word,FactsJson FROM ReviewReportCases WHERE ReportId=$report ORDER BY CaseKey;", ("$report", report.Value));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            using var facts = JsonDocument.Parse(reader.GetString(2));
            foreach (var (name, side) in new[] { ("before", Side.Before), ("after", Side.After) })
            {
                var observed = facts.RootElement.GetProperty(name).Deserialize<ReviewCaseSideFacts>(ReviewJson.Options)!;
                if (observed.Completion is Completion.Stopped or Completion.Unavailable)
                    yield return new TrialStoppedWord(reader.GetString(0), reader.GetString(1), side, observed.StopReasons, observed.StopDetails ?? [])
                    { Outcome = observed.Outcome };
            }
        }
    }

    private static SparseReportHydrator.DeltaHeader RequireDetail(SqliteConnection connection, SqliteTransaction transaction, string project, ReviewReportId report)
    {
        using var command = PageCommand(connection, transaction,
            "SELECT DetailAvailable,SummaryJson FROM ReviewReports WHERE ProjectKey=$project AND ReportId=$report;", ("$project", project), ("$report", report.Value));
        using var reader = command.ExecuteReader();
        if (reader.Read() && reader.GetInt64(0) != 0)
            return SparseReportHydrator.ReadHeader(connection, transaction, report.Value, reader.GetString(1));
        var uri = $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report.Value)}";
        var evicted = reader.HasRows ? JsonSerializer.Deserialize<ReportView>(reader.GetString(1), ReviewJson.Options)?.Limitations
            .FirstOrDefault(item => item.Code is ReviewReportRetention.ReleasedCode or ReviewReportRetention.SupersededCode or "store-budget") : null;
        var reason = evicted?.Code ?? "not-retained";
        throw new ReviewDetailUnavailableException(reason, uri, evicted?.Text);
    }
    private static long Count(SqliteConnection connection, SqliteTransaction transaction, string sql, List<(string, object?)> args)
    {
        using var command = PageCommand(connection, transaction, sql + ";", args.ToArray());
        return (long)command.ExecuteScalar()!;
    }
    private static byte[] ReadSortKey(string value)
    {
        try { return Convert.FromBase64String(value); }
        catch (FormatException) { throw new ReviewCursorInvalidException(); }
    }
    private static string[] ReadTuple(string json, int length)
    {
        try
        {
            var tuple = JsonSerializer.Deserialize<string[]>(json);
            return tuple is not null && tuple.Length == length && tuple.All(value => value is not null)
                ? tuple : throw new ReviewCursorInvalidException();
        }
        catch (JsonException) { throw new ReviewCursorInvalidException(); }
    }
    private static SqliteCommand PageCommand(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string, object?)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private sealed record CaseIndexFacts(bool NewNoParse, bool NewApprovedLoss, bool NewlyAcceptedNegative,
        IReadOnlyList<ReviewFlagId> Flags, IReadOnlyList<string> Limitations, ReviewCaseSideFacts Before, ReviewCaseSideFacts After,
        bool ReadingsAvailable, bool ExpectationsAvailable, bool SourcesAvailable, bool? Changed,
        SideTotals? BeforeCounts, SideTotals? AfterCounts, int? BeforeReadings = null, int? AfterReadings = null);
}

internal static class ReviewReportPages
{
    internal static bool IsEventSection(string section) => section is "parser-work" or "warnings" or "parsimony" or "effects" or "evidence";
    internal static string SectionKey(string section) => "\u001fsection:" + section;
    internal static string Unit(string section) => section switch
    {
        "parser-work" => "rows", "warnings" => "diagnostics", "parsimony" => "findings",
        "effects" => "operations", "evidence" => "bindings", _ => throw new ArgumentException("Unknown section.")
    };
    internal static bool IsSectionRow(string section, ReviewRow row) => section switch
    {
        "parser-work" => row is ReviewWordRow, "warnings" => row is DiagnosticRow,
        "parsimony" => row is FindingRow, "effects" => row is EffectRow,
        "evidence" => row is EvidenceRow or SetRow, _ => false
    };
}
