using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Runtime.Review;

namespace SIL.Motif.Worker.Store;

/// <summary>Trial-level assessment and count provenance stored alongside a sparse review report.</summary>
public sealed record ReviewReportProvenance(
    string BaselineSemantic,
    IReadOnlyDictionary<string, string>? ParserVersions,
    IReadOnlyList<EntryMergeStep>? EntryMerges,
    IReadOnlyList<string> BeforeAssessmentIds,
    IReadOnlyList<string> AfterAssessmentIds,
    int TotalSubmitted,
    int MeasuredCount,
    int ParsedBeforeCount,
    int GoldParsedBeforeCount)
{
    /// <summary>Expanded word forms submitted (including lowercase expansions when recorded).</summary>
    public int ExpandedCount { get; init; }
    /// <summary>Expanded forms measured completely on the after side.</summary>
    public int FinishedCount { get; init; }
    /// <summary>Before-side forms dispatched or reused.</summary>
    public int BeforeDispatchedCount { get; init; }
    /// <summary>Before-side forms measured completely.</summary>
    public int BeforeFinishedCount { get; init; }
    /// <summary>After-side forms dispatched.</summary>
    public int AfterDispatchedCount { get; init; }
    /// <summary>After-side forms measured completely.</summary>
    public int AfterFinishedCount { get; init; }
    /// <summary>Whether every expanded form was measured on both sides without interruption.</summary>
    public bool ComparisonComplete { get; init; }
    /// <summary>Frozen Proposal revision captured with the Trial.</summary>
    public string? ProposalRevision { get; init; }
    /// <summary>Frozen Baseline bundle digest captured with the Trial.</summary>
    public string? BaselineBundle { get; init; }
    /// <summary>Distinct expanded forms completely measured on both sides (for delta-fast ReadingDeltaCounts).</summary>
    public int? MeasuredFormsCount { get; init; }
    /// <summary>Of those, distinct expanded forms with at least one lexicon-backed Reading before the Trial.</summary>
    public int? ParsedBeforeFormsCount { get; init; }
}

/// <summary>The frozen manifest, summary and estimated index cost for one report publication.</summary>
public sealed record ReviewReportPublication(string ProjectKey, string ProposalId, string TrialJobId,
    string ManifestDigest, ReportView Summary, IReadOnlyList<string> InputReferences, long EstimatedDetailBytes)
{
    /// <summary>Sections whose complete rows the producer captured, including explicitly empty sections.</summary>
    public IReadOnlyList<string> AvailableSections { get; init; } = [];

    /// <summary>Rows from retained report evidence in their deterministic section order.</summary>
    public IAsyncEnumerable<ReviewSectionItem>? SectionItems { get; init; }

    /// <summary>Whether unchanged ordinary cases and unchanged work rows are omitted from SQLite index tables.</summary>
    public bool IsDeltaIndexed { get; init; }

    /// <summary>Case keys that must stay indexed even when unchanged and without memberships.</summary>
    public IReadOnlyCollection<string>? ExplicitCaseKeys { get; init; }

    /// <summary>Compact assessment and denominator provenance persisted on the report header.</summary>
    public ReviewReportProvenance? Provenance { get; init; }

    /// <summary>When set, storing is refused unless the Trial's newest report is still this one.</summary>
    public LatestReport? CombinedFrom { get; init; }

    /// <summary>When set, copies retained section rows (<c>evidence</c>, <c>warnings</c>, <c>parsimony</c>) from this report instead of re-streaming them.</summary>
    public string? CopySectionsFromReportId { get; init; }
}

/// <summary>The newest report of a Trial as a publication read it; <paramref name="ReportId"/> is null when it had none.</summary>
public sealed record LatestReport(string? ReportId);

/// <summary>The Trial's newest report changed after the publication read it, so nothing was stored.</summary>
public sealed class ReviewReportMovedException() : Exception(
    "The Trial's report changed while this one was being built. Run the command again.");

/// <summary>One retained section row and the scalar selectors used to find it.</summary>
public sealed record ReviewSectionItem(string Section, ReviewRow Row, string? Set = null, string? Outcome = null,
    IReadOnlyList<ReviewFlagId>? Flags = null, bool Changed = false, bool Incomplete = false, string? Group = null);

/// <summary>What publishing a report did: the rows it wrote, the statements it prepared, and the cases it read.</summary>
internal sealed class ReviewReportWork
{
    public long Rows { get; set; }
    public long Statements { get; set; }
    public long CasesRead { get; set; }
}

/// <summary>The stored summary and retained input references for a report.</summary>
public sealed record StoredReviewReport(ReportView Summary, bool DetailAvailable, IReadOnlyList<string> InputReferences)
{
    /// <summary>Compact assessment and denominator provenance when captured.</summary>
    public ReviewReportProvenance? Provenance { get; init; }
}

/// <summary>Publishes immutable review summaries and complete detail indexes in one transaction.</summary>
public sealed partial class ReviewReportRepository(MotifDatabase database, long detailBudget = ReviewReportRepository.DefaultDetailBudget)
{
    /// <summary>Review detail bytes held before older detail of a proposal is released (never the newest report): 100 MB.</summary>
    public const long DefaultDetailBudget = 100_000_000;
    private readonly long _budget = detailBudget;

    /// <summary>Where the work of publishing is counted, when a caller sets one.</summary>
    internal static readonly AsyncLocal<ReviewReportWork?> Work = new();

    // Says whether older detail was released, that this report is whole and the Trial result complete.
    private Limitation OverBudgetLimitation(long detailBytes, bool releasedOlder) => new(ReviewReportRetention.OverBudgetCode, [],
        $"This report's detail is {FormatSize(detailBytes)}, over the {FormatSize(_budget)} review detail budget, so " +
        (releasedOlder ? "the detail of older reports was released to make room and " : "older reports' detail is still held until the next Trial's report releases it, and ") +
        "this report's detail was kept whole. The Trial result itself is complete.", []);

    private static string FormatSize(long bytes) =>
        bytes >= 1_000_000 ? $"about {bytes / 1_000_000} MB" : $"{bytes} bytes";
    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>
    /// The SQL expression that orders a Proposal's reports by when each last became the one Apply judges: the republication
    /// time when there is one, else the creation time. <paramref name="alias"/> is the table alias, or empty.
    /// </summary>
    public static string JudgedAtSql(string alias = "")
    {
        var prefix = alias.Length == 0 ? "" : alias + ".";
        return $"COALESCE(json_extract({prefix}SummaryJson, '$.judgedUtc'), {prefix}CreatedUtc)";
    }

    internal (string? ReportId, string? ReportDigest) FindTrialReportBinding(string jobId, string projectKey, string proposalId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = Command(connection, transaction,
            $"""
            SELECT ReportId, ManifestDigest FROM ReviewReports
            WHERE TrialJobId=$job AND ProjectKey=$project AND ProposalId=$proposal
            ORDER BY {JudgedAtSql()} DESC, ReportId DESC LIMIT 1;
            """, ("$job", jobId), ("$project", projectKey), ("$proposal", proposalId));
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.GetString(1)) : (null, null);
    }

    internal bool HasReportForJob(string jobId)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM ReviewReports WHERE TrialJobId=$job LIMIT 1;";
        command.Parameters.AddWithValue("$job", jobId);
        return command.ExecuteScalar() is not null;
    }

    internal (HashSet<string> CaseKeys, bool IsDeltaIndexed, bool DetailAvailable) ReadStoredCaseKeys(ReviewReportId id)
    {
        using var connection = _database.OpenConnection();
        using var header = connection.CreateCommand();
        header.CommandText = "SELECT IsDeltaIndexed, DetailAvailable FROM ReviewReports WHERE ReportId=$id;";
        header.Parameters.AddWithValue("$id", id.Value);
        bool isDeltaIndexed;
        bool detailAvailable;
        using (var row = header.ExecuteReader())
        {
            if (!row.Read()) return (new HashSet<string>(StringComparer.Ordinal), false, false);
            isDeltaIndexed = row.GetInt64(0) != 0;
            detailAvailable = row.GetInt64(1) != 0;
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (!detailAvailable) return (keys, isDeltaIndexed, false);
        using var cases = connection.CreateCommand();
        cases.CommandText = "SELECT CaseKey FROM ReviewReportCases WHERE ReportId=$id;";
        cases.Parameters.AddWithValue("$id", id.Value);
        using var reader = cases.ExecuteReader();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return (keys, isDeltaIndexed, true);
    }

    internal (string ReportId, string ManifestDigest)? ReadLatestForTrial(string jobId)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = Command(connection, transaction,
            $"""
            SELECT ReportId, ManifestDigest FROM ReviewReports
            WHERE TrialJobId=$job
            ORDER BY {JudgedAtSql()} DESC, ReportId DESC LIMIT 1;
            """, ("$job", jobId));
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.GetString(1)) : null;
    }

    /// <summary>Stores a complete streamed index or an explicitly unavailable detail summary.</summary>
    public async Task<ReviewReportId> PublishAsync(ReviewReportPublication publication,
        IAsyncEnumerable<ReviewCaseDelta> cases, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publication);
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentOutOfRangeException.ThrowIfNegative(publication.EstimatedDetailBytes);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var rows = new RowWriter(connection, transaction);
        if (publication.CombinedFrom is { } read)
        {
            using var newest = Command(connection, transaction,
                $"SELECT ReportId FROM ReviewReports WHERE TrialJobId=$job ORDER BY {JudgedAtSql()} DESC, ReportId DESC LIMIT 1;",
                ("$job", publication.TrialJobId));
            if (newest.ExecuteScalar() as string != read.ReportId) throw new ReviewReportMovedException();
        }
        using (var existing = Command(connection, transaction,
            "SELECT ReportId FROM ReviewReports WHERE ProjectKey=$project AND ManifestDigest=$digest;",
            ("$project", publication.ProjectKey), ("$digest", publication.ManifestDigest)))
        {
            if (existing.ExecuteScalar() is string id)
            {
                // Producing again makes it the one Apply judges; JudgedUtc records that.
                using var stored = Command(connection, transaction, "SELECT SummaryJson FROM ReviewReports WHERE ReportId=$id;", ("$id", id));
                var summary = JsonSerializer.Deserialize<ReportView>((string)stored.ExecuteScalar()!, ReviewJson.Options)!;
                var restamped = JsonSerializer.Serialize(summary with
                { JudgedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) }, ReviewJson.Options);
                using var restamp = Command(connection, transaction, "UPDATE ReviewReports SET SummaryJson=$json,SummaryDigest=$hash WHERE ReportId=$id;",
                    ("$json", restamped), ("$hash", Hash(restamped)), ("$id", id));
                restamp.ExecuteNonQuery();
                transaction.Commit();
                return new ReviewReportId(id);
            }
        }
        string status;
        using (var proposal = Command(connection, transaction, "SELECT Status FROM Proposals WHERE ProposalId=$id;",
            ("$id", publication.ProposalId)))
            status = proposal.ExecuteScalar() as string ?? throw new InvalidOperationException("Proposal does not exist.");
        var released = !ProposalLifecycle.KeepsWordDetail(status);
        var reportId = new ReviewReportId("review-report/" + Guid.NewGuid().ToString("N"));
        var superseded = false;
        var deferSourceRelease = false;
        var estimatedBytes = publication.EstimatedDetailBytes;
        {
            var evictedProposals = new HashSet<string>(StringComparer.Ordinal);
            var overBudget = false;
            var sourceToCopy = !released ? publication.CopySectionsFromReportId : null;
            if (sourceToCopy is { } checkSource)
            {
                using var check = Command(connection, transaction, """
                    SELECT r.DetailAvailable,
                           EXISTS (
                               SELECT 1 FROM ReviewReportEvents e
                               WHERE e.ReportId = r.ReportId
                                 AND substr(e.CaseKey, 1, 9) = char(31) || 'section:'
                                 AND e.Ordinal = -1
                           ),
                           COALESCE((
                               SELECT SUM(COALESCE(length(e.FactsJson), 0) + COALESCE(length(p.Payload), 0) + 512)
                               FROM ReviewReportEvents e
                               LEFT JOIN AssessmentWordPayloads p ON p.Hash = e.PayloadHash
                               WHERE e.ReportId = r.ReportId
                                 AND substr(e.CaseKey, 1, 9) = char(31) || 'section:'
                           ), 0)
                    FROM ReviewReports r
                    WHERE r.ReportId = $source;
                    """, ("$source", checkSource));
                using var reader = check.ExecuteReader();
                if (!reader.Read() || reader.GetInt64(0) == 0 || reader.GetInt64(1) == 0)
                    throw new ReviewReportMovedException();
                estimatedBytes = checked(estimatedBytes + reader.GetInt64(2));
            }
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (!released && estimatedBytes > _budget - Math.Min(_budget, DetailBytesHeld(connection, transaction)))
            {
                superseded = ReviewReportRetention.Supersede(connection, transaction, publication.ProposalId, now, sourceToCopy);
                deferSourceRelease = sourceToCopy is not null;
                var held = DetailBytesHeld(connection, transaction);
                evictedProposals.UnionWith(ReviewReportRetention.EvictOthers(connection, transaction, publication.ProposalId,
                    estimatedBytes, _budget, held, now));
                overBudget = estimatedBytes > _budget;
            }
            var available = !released;
            var summary = publication.Summary with { ReportId = reportId.Value, ReportDigest = publication.ManifestDigest };
            if (overBudget)
                summary = summary with { Limitations = summary.Limitations.Concat([OverBudgetLimitation(estimatedBytes, superseded || deferSourceRelease || evictedProposals.Count > 0)]).ToArray() };
            var summaryJson = JsonSerializer.Serialize(summary, ReviewJson.Options);
            var provenanceJson = publication.Provenance is null ? null : JsonSerializer.Serialize(publication.Provenance, ReviewJson.Options);
            Execute(connection, transaction,
                "INSERT INTO ReviewReports (ReportId,ProjectKey,ProposalId,TrialJobId,ManifestDigest,SummaryJson,SummaryDigest,InputReferencesJson,DetailAvailable,DetailBytes,CreatedUtc,IsDeltaIndexed,ProvenanceJson) " +
                "VALUES ($id,$project,$proposal,$job,$manifest,$summary,$hash,$refs,$available,0,$created,$delta,$provenance);",
                ("$id", reportId.Value), ("$project", publication.ProjectKey), ("$proposal", publication.ProposalId),
                ("$job", publication.TrialJobId), ("$manifest", publication.ManifestDigest), ("$summary", summaryJson),
                ("$hash", Hash(summaryJson)), ("$refs", JsonSerializer.Serialize(released ? [] : publication.InputReferences)),
                ("$available", available ? 1 : 0), ("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
                ("$delta", publication.IsDeltaIndexed ? 1 : 0), ("$provenance", provenanceJson));
            long detailBytes = 0;
            var explicitCaseKeys = publication.ExplicitCaseKeys is { Count: > 0 } explicitList
                ? new HashSet<string>(explicitList, StringComparer.Ordinal) : null;
            const int PayloadBatchSize = 256;
            const int ParallelPayloadThreshold = 16;
            var maxParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
            var pendingPayloads = new List<PendingEventPayload>(PayloadBatchSize);
            void FlushPayloads()
            {
                if (pendingPayloads.Count == 0) return;
                cancellationToken.ThrowIfCancellationRequested();
                var count = pendingPayloads.Count;
                var prepared = new (byte[] Hash, byte[] Payload, string Digest)[count];
                if (count >= ParallelPayloadThreshold && maxParallelism > 1)
                {
                    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = cancellationToken },
                        index => prepared[index] = PrepareRowPayload(pendingPayloads[index].Row));
                }
                else
                {
                    for (var index = 0; index < count; index++)
                        prepared[index] = PrepareRowPayload(pendingPayloads[index].Row);
                }
                // Write in original order so stored output stays deterministic.
                for (var index = 0; index < count; index++)
                {
                    var itemPayload = pendingPayloads[index];
                    var (hash, payload, digest) = prepared[index];
                    detailBytes = checked(detailBytes + payload.Length);
                    rows.Execute(
                        "INSERT INTO AssessmentWordPayloads (Hash, Payload) VALUES ($hash, $payload) ON CONFLICT(Hash) DO UPDATE SET Payload = CASE WHEN Payload = excluded.Payload THEN Payload ELSE NULL END;",
                        ("$hash", hash), ("$payload", payload));
                    var json = itemPayload.SectionItem is { } sectionRow
                        ? JsonSerializer.Serialize(new { kind = "section-row", caseKey = (sectionRow.Row as WordRow)?.CaseKey,
                            digest, sectionRow.Set, sectionRow.Outcome,
                            Flags = sectionRow.Flags ?? [], sectionRow.Changed, sectionRow.Incomplete, sectionRow.Group,
                            Sets = sectionRow.Row is WordRow word ? word.SetIds : [] }, ReviewJson.Options)
                        : JsonSerializer.Serialize(new { kind = itemPayload.Kind, digest, id = itemPayload.Id, side = itemPayload.Side }, ReviewJson.Options);
                    detailBytes = checked(detailBytes + Cost(json));
                    rows.Execute(
                        "INSERT INTO ReviewReportEvents (ReportId,CaseKey,Ordinal,FactsJson,PayloadHash) VALUES ($id,$case,$ordinal,$facts,$hash);",
                        ("$id", reportId.Value), ("$case", itemPayload.CaseKey), ("$ordinal", itemPayload.Ordinal),
                        ("$facts", json), ("$hash", hash));
                }
                pendingPayloads.Clear();
            }
            void QueuePayload(PendingEventPayload entry)
            {
                pendingPayloads.Add(entry);
                if (pendingPayloads.Count >= PayloadBatchSize) FlushPayloads();
            }
            if (available)
            {
                await foreach (var item in cases.WithCancellation(cancellationToken))
                {
                    if (Work.Value is { } workCounter) workCounter.CasesRead++;
                    if (item.CaseKey.StartsWith("\u001f", StringComparison.Ordinal))
                        throw new InvalidDataException("The review case key uses a reserved prefix.");
                    if (publication.IsDeltaIndexed && !IsMaterialCase(item, explicitCaseKeys))
                        continue;
                    var referenceIds = item.Memberships.Where(member => member.Role is "reference" or "regression")
                        .SelectMany(member => member.ExpectationIds).ToHashSet(StringComparer.Ordinal);
                    var beforeCounts = CountSide(item, item.Before, referenceIds);
                    var afterCounts = CountSide(item, item.After, referenceIds);
                    int? beforeReadings = null, afterReadings = null;
                    if (publication.IsDeltaIndexed && item.Readings is { } readingsList)
                    {
                        var beforeCount = 0;
                        var afterCount = 0;
                        for (var r = 0; r < readingsList.Count; r++)
                        {
                            if (readingsList[r].Side == Side.Before) beforeCount++;
                            else if (readingsList[r].Side == Side.After) afterCount++;
                        }
                        beforeReadings = beforeCount;
                        afterReadings = afterCount;
                    }
                    var factsPayload = new CaseFactsPayload(
                        item.NewNoParse,
                        item.NewApprovedLoss,
                        item.NewlyAcceptedNegative,
                        item.Flags,
                        item.Limitations,
                        item.Before,
                        item.After,
                        beforeCounts,
                        afterCounts,
                        beforeReadings,
                        afterReadings,
                        item.Readings is not null,
                        item.AssertionsCaptured || item.Assertions.Count > 0,
                        item.Sources is not null,
                        item.Limitations.Contains(ReviewCaseClassifier.ReadingIdentityUnavailable) ? null :
                            item.Changed ?? (item.NewNoParse || item.NewApprovedLoss || item.NewlyAcceptedNegative ||
                                item.ReadingLosses.Count > 0 ? true : null),
                        item.LossKind);
                    var facts = JsonSerializer.Serialize(factsPayload, ReviewJson.Options);
                    detailBytes = checked(detailBytes + Cost(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId, facts));
                    var normalizedWord = item.Word.IsNormalized(NormalizationForm.FormD)
                        ? item.Word : item.Word.Normalize(NormalizationForm.FormD);
                    rows.Execute("INSERT INTO ReviewReportCases VALUES ($id,$case,$wordkey,$word,$ws,$wordSort,$wsSort,$facts);",
                        ("$id", reportId.Value), ("$case", item.CaseKey), ("$wordkey", item.WordKey),
                        ("$word", item.Word), ("$ws", item.WritingSystemId),
                        ("$wordSort", Encoding.BigEndianUnicode.GetBytes(normalizedWord)),
                        ("$wsSort", Encoding.BigEndianUnicode.GetBytes(item.WritingSystemId ?? "")), ("$facts", facts));
                    var ordinal = 0;
                    foreach (var membership in item.Memberships)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var json = JsonSerializer.Serialize(membership, ReviewJson.Options);
                        detailBytes = checked(detailBytes + Cost(json));
                        rows.Execute("INSERT INTO ReviewReportMemberships VALUES ($id,$case,$ordinal,$set,$role,$cell,$variant,$facts);",
                            ("$id", reportId.Value), ("$case", item.CaseKey), ("$ordinal", ordinal++),
                            ("$set", membership.SetId), ("$role", membership.Role), ("$cell", membership.CellId),
                            ("$variant", membership.VariantId), ("$facts", json));
                    }
                    ordinal = 0;
                    foreach (var reading in item.ReadingLosses)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var json = JsonSerializer.Serialize(reading, ReviewJson.Options);
                        detailBytes = checked(detailBytes + Cost(json));
                        rows.Execute(
                            "INSERT INTO ReviewReportEvents (ReportId,CaseKey,Ordinal,FactsJson,PayloadHash) VALUES ($id,$case,$ordinal,$facts,NULL);",
                            ("$id", reportId.Value), ("$case", item.CaseKey), ("$ordinal", ordinal++), ("$facts", json));
                    }
                    void AddArtifact(string kind, ReviewRow row)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var id = row switch { ExpectationRow expectation => expectation.Id, SourceRow source => source.Id, _ => null };
                        var side = row is ReadingRow observed ? observed.Side : (Side?)null;
                        QueuePayload(new PendingEventPayload(item.CaseKey, ordinal++, row, kind, id, side, null));
                    }
                    foreach (var assertion in item.Assertions)
                    {
                        var row = new ExpectationRow(assertion.Id,
                            assertion.WholeWordNegative ? ExpectationAssertion.WholeWordNegative : ExpectationAssertion.CorrectReading,
                            assertion.Authority, assertion.ActorId, assertion.RevisionId,
                            string.IsNullOrEmpty(assertion.ReadingIdentity) ? null : assertion.ReadingIdentity, assertion.SourceRefs,
                            ExpectationState(assertion, item.Before), ExpectationState(assertion, item.After))
                        { Context = assertion.Context };
                        AddArtifact("expectation", row);
                    }
                    if (item.Sources is not null)
                        foreach (var source in item.Sources)
                            AddArtifact("source", source);
                    if (item.Readings is not null && (!publication.IsDeltaIndexed || ShouldPersistReadingEvents(item)))
                        foreach (var reading in item.Readings)
                            AddArtifact("reading", reading);
                }
                FlushPayloads();
            }
            if (available)
            {
                if (sourceToCopy is { } sourceReportId)
                {
                    using (var bytesCommand = Command(connection, transaction, """
                        SELECT COALESCE(SUM(COALESCE(length(e.FactsJson), 0) + COALESCE(length(p.Payload), 0) + 512), 0)
                        FROM ReviewReportEvents e
                        LEFT JOIN AssessmentWordPayloads p ON p.Hash = e.PayloadHash
                        WHERE e.ReportId = $source AND substr(e.CaseKey, 1, 9) = char(31) || 'section:';
                        """, ("$source", sourceReportId)))
                    {
                        detailBytes = checked(detailBytes + Convert.ToInt64(bytesCommand.ExecuteScalar(), CultureInfo.InvariantCulture));
                    }
                    Execute(connection, transaction, """
                        INSERT INTO ReviewReportEvents (ReportId, CaseKey, Ordinal, FactsJson, PayloadHash)
                        SELECT $id, CaseKey, Ordinal, FactsJson, PayloadHash
                        FROM ReviewReportEvents
                        WHERE ReportId = $source AND substr(CaseKey, 1, 9) = char(31) || 'section:';
                        """, ("$id", reportId.Value), ("$source", sourceReportId));
                    if (deferSourceRelease)
                    {
                        ReviewReportRetention.ReleaseSingle(connection, transaction, sourceReportId, now);
                        superseded = true;
                    }
                }
                else
                {
                    var sectionOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var section in publication.AvailableSections)
                    {
                        if (!ReviewReportPages.IsEventSection(section) || !sectionOrdinals.TryAdd(section, 0))
                            throw new ArgumentException("Unknown or duplicate retained review section.", nameof(publication));
                        var key = ReviewReportPages.SectionKey(section);
                        detailBytes = checked(detailBytes + Cost(key));
                        rows.Execute(
                            "INSERT INTO ReviewReportEvents (ReportId,CaseKey,Ordinal,FactsJson,PayloadHash) VALUES ($id,$case,-1,$facts,NULL);",
                            ("$id", reportId.Value), ("$case", key), ("$facts", "{}"));
                    }
                    if (publication.SectionItems is not null)
                    {
                        await foreach (var item in publication.SectionItems.WithCancellation(cancellationToken))
                        {
                            if (!sectionOrdinals.TryGetValue(item.Section, out var ordinal) || !ReviewReportPages.IsSectionRow(item.Section, item.Row))
                                throw new InvalidDataException("A section row does not match its captured section.");
                            QueuePayload(new PendingEventPayload(ReviewReportPages.SectionKey(item.Section), ordinal, item.Row,
                                "section-row", null, null, item));
                            sectionOrdinals[item.Section] = checked(ordinal + 1);
                        }
                        FlushPayloads();
                    }
                }
            }
            if (!available)
            {
                ReviewReportRetention.DeleteRows(connection, transaction, reportId.Value);
                summary = summary with { DetailAvailability = DetailAvailability.Unavailable, Page = null, Word = null, Trace = null,
                    Limitations = summary.Limitations.Concat([new Limitation(ReviewReportRetention.ReleasedCode, [],
                        "Report detail was released after the Proposal decision.", [])]).ToArray() };
                summaryJson = JsonSerializer.Serialize(summary, ReviewJson.Options);
                Execute(connection, transaction, "UPDATE ReviewReports SET SummaryJson=$summary,SummaryDigest=$hash,DetailAvailable=0,DetailBytes=0 WHERE ReportId=$id;",
                    ("$summary", summaryJson), ("$hash", Hash(summaryJson)), ("$id", reportId.Value));
            }
            else
            {
                if (detailBytes > _budget && !overBudget)
                {
                    summary = summary with { Limitations = summary.Limitations.Concat([OverBudgetLimitation(detailBytes, superseded || evictedProposals.Count > 0)]).ToArray() };
                    summaryJson = JsonSerializer.Serialize(summary, ReviewJson.Options);
                    Execute(connection, transaction, "UPDATE ReviewReports SET SummaryJson=$summary,SummaryDigest=$hash WHERE ReportId=$id;",
                        ("$summary", summaryJson), ("$hash", Hash(summaryJson)), ("$id", reportId.Value));
                }
                Execute(connection, transaction, "UPDATE ReviewReports SET DetailBytes=$bytes WHERE ReportId=$id;",
                    ("$bytes", detailBytes), ("$id", reportId.Value));
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!available || superseded || evictedProposals.Count > 0)
                AssessmentRetention.RemoveUnusedPayloads(connection, transaction);
            transaction.Commit();
            return reportId;
        }
    }

    internal static bool IsMaterialCase(ReviewCaseDelta item, HashSet<string>? explicitCaseKeys) =>
        item.Changed != false
        || item.ReadingLosses.Count > 0
        || item.Flags.Count > 0
        || item.Before.Completion != Completion.Complete
        || item.After.Completion != Completion.Complete
        || item.NewNoParse
        || item.NewApprovedLoss
        || item.NewlyAcceptedNegative
        || item.NewlyRejectedNegative
        || item.Limitations.Count > 0 && !HasOnlyMissingWritingSystem(item)
        || (explicitCaseKeys is not null && explicitCaseKeys.Contains(item.CaseKey));

    // A word with no writing system carries this limitation alone; a read rebuilds such a case from the inputs.
    private static bool HasOnlyMissingWritingSystem(ReviewCaseDelta item) =>
        item.Limitations is [ReviewCaseClassifier.AssertionIdentityUnavailable]
        && item.Memberships.Count == 0
        && item.Assertions.Count == 0;

    internal static bool ShouldPersistReadingEvents(ReviewCaseDelta item) =>
        item.Changed != false
        || item.ReadingLosses.Count > 0
        || item.Flags.Count > 0
        || item.Before.Completion != Completion.Complete
        || item.After.Completion != Completion.Complete;

    internal static ReviewRow ReadStoredRow(byte[]? compressedPayload, string? expectedDigestHex)
    {
        if (compressedPayload is null) throw new InvalidDataException("A retained review row payload is missing.");
        var jsonBytes = StoredPayload.DecompressBytes(compressedPayload);
        if (expectedDigestHex is not null &&
            !string.Equals(Convert.ToHexStringLower(SHA256.HashData(jsonBytes)), expectedDigestHex, StringComparison.Ordinal))
            throw new InvalidDataException("A retained review row payload digest does not match.");
        return JsonSerializer.Deserialize<ReviewRow>(jsonBytes, ReviewJson.Options)
            ?? throw new InvalidDataException("Invalid retained review row.");
    }

    // Detail is budgeted by the review detail it holds, not by the whole store, which review detail cannot shrink.
    private static long DetailBytesHeld(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, "SELECT COALESCE(SUM(DetailBytes),0) FROM ReviewReports WHERE DetailAvailable=1;");
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Reads a frozen summary, rejecting damaged stored summary bytes.</summary>
    public StoredReviewReport? ReadManifest(ReviewReportId id)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SummaryJson,SummaryDigest,DetailAvailable,InputReferencesJson,ProvenanceJson FROM ReviewReports WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$id", id.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var json = reader.GetString(0);
        if (Hash(json) != reader.GetString(1)) throw new InvalidDataException("Review summary digest does not match.");
        var provenance = reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<ReviewReportProvenance>(reader.GetString(4), ReviewJson.Options);
        return new StoredReviewReport(JsonSerializer.Deserialize<ReportView>(json, ReviewJson.Options)!, reader.GetInt64(2) != 0,
            JsonSerializer.Deserialize<string[]>(reader.GetString(3))!) { Provenance = provenance };
    }

    /// <summary>Reads only a report's pins, so a caller that needs no summary does not load or parse it.</summary>
    public ReportPins? ReadPins(ReviewReportId id)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(SummaryJson,'$.pins') FROM ReviewReports WHERE ReportId=$id;";
        command.Parameters.AddWithValue("$id", id.Value);
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ReportPins>(json, ReviewJson.Options) : null;
    }

    internal sealed record SideTotals(long ApprovedMatched, long ApprovedMissing, long ApprovedUnknown,
        long ReferenceMatched, long ReferenceMissing, long ReferenceUnknown);

    internal static SideTotals? CountSide(ReviewCaseDelta item, ReviewCaseSideFacts side, HashSet<string> referenceIds)
    {
        if (!item.AssertionsCaptured && item.Assertions.Count == 0) return null;
        static (long Matched, long Missing, long Unknown) Count(IEnumerable<ReviewAssertion> assertions, ReviewCaseSideFacts side)
        {
            long matched = 0, missing = 0, unknown = 0;
            foreach (var group in assertions.GroupBy(assertion => string.IsNullOrWhiteSpace(assertion.ReadingIdentity)
                         ? "assertion:" + assertion.Id : assertion.ReadingIdentity, StringComparer.Ordinal))
            {
                if (group.Any(assertion => assertion.Eligible && assertion.Morphology is not null && !string.IsNullOrWhiteSpace(assertion.ReadingIdentity) &&
                        side.MatchedExpectationIds.Contains(assertion.Id))) matched++;
                else if (group.All(assertion => assertion.Eligible && assertion.Morphology is not null && !string.IsNullOrWhiteSpace(assertion.ReadingIdentity) &&
                             side.MissingExpectationIds.Contains(assertion.Id))) missing++;
                else unknown++;
            }
            return (matched, missing, unknown);
        }
        var eligible = item.Assertions.Where(assertion => !assertion.WholeWordNegative);
        var approved = Count(eligible.Where(assertion => assertion.Approved), side);
        var reference = Count(eligible.Where(assertion => !assertion.Approved && referenceIds.Contains(assertion.Id)), side);
        return new(approved.Matched, approved.Missing, approved.Unknown, reference.Matched, reference.Missing, reference.Unknown);
    }

    internal static ExpectationOutcome ExpectationState(ReviewAssertion assertion, ReviewCaseSideFacts side)
    {
        if (!assertion.Eligible) return ExpectationOutcome.Unknown;
        if (assertion.WholeWordNegative)
            return side.Parsed == true ? ExpectationOutcome.Missing : side.Completion == Completion.Complete && side.Parsed == false
                ? ExpectationOutcome.Matched : ExpectationOutcome.Unknown;
        if (side.MatchedExpectationIds.Contains(assertion.Id)) return ExpectationOutcome.Matched;
        if (side.MissingExpectationIds.Contains(assertion.Id)) return ExpectationOutcome.Missing;
        return ExpectationOutcome.Unknown;
    }

    private static long Cost(params string?[] values) => 512 + values.Sum(value => (long)Encoding.UTF8.GetByteCount(value ?? "") * 4);
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object?)[] args)
    {
        using var command = Command(connection, transaction, sql, args);
        var written = command.ExecuteNonQuery();
        if (Work.Value is { } work) work.Rows += written;
    }

    // Preparing costs more than running a one-row insert, so each statement is prepared once for all its rows.
    private sealed class RowWriter(SqliteConnection connection, SqliteTransaction transaction) : IDisposable
    {
        private readonly Dictionary<string, SqliteCommand> _prepared = new(StringComparer.Ordinal);

        public void Execute(string sql, params (string Name, object? Value)[] args)
        {
            if (!_prepared.TryGetValue(sql, out var command))
                _prepared[sql] = command = Command(connection, transaction, sql, args);
            else
                foreach (var (name, value) in args) command.Parameters[name].Value = value ?? DBNull.Value;
            var written = command.ExecuteNonQuery();
            if (Work.Value is { } work) work.Rows += written;
        }

        public void Dispose()
        {
            foreach (var command in _prepared.Values) command.Dispose();
        }
    }

    private readonly record struct PendingEventPayload(string CaseKey, int Ordinal, ReviewRow Row,
        string Kind, string? Id, Side? Side, ReviewSectionItem? SectionItem);

    private sealed record CaseFactsPayload(
        bool NewNoParse,
        bool NewApprovedLoss,
        bool NewlyAcceptedNegative,
        IReadOnlyList<ReviewFlagId> Flags,
        IReadOnlyList<string> Limitations,
        ReviewCaseSideFacts Before,
        ReviewCaseSideFacts After,
        SideTotals? BeforeCounts,
        SideTotals? AfterCounts,
        int? BeforeReadings,
        int? AfterReadings,
        bool ReadingsAvailable,
        bool ExpectationsAvailable,
        bool SourcesAvailable,
        bool? Changed,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TrialChangeKind? LossKind);

    private static (byte[] Hash, byte[] Payload, string Digest) PrepareRowPayload(ReviewRow row)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options);
        return StoredPayload.CompressWithDigest(bytes);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string, object?)[] args)
    {
        if (Work.Value is { } work) work.Statements++;
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
