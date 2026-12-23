using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Runtime.Review;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Worker.Store;

public sealed partial class ReviewReportRepository
{
    // A list names a word once, though a report keeps a case for each wordform and set member.
    private static ReviewWordIdentity WordsOf(SqliteConnection connection, SqliteTransaction transaction,
        FrozenReviewInputs? inputs, ReviewReportId report)
    {
        if (inputs is not null)
            return new ReviewWordIdentity(inputs.Cases.Select(item => (item.Word, item.WritingSystemId)));
        // Only a spelling with cases both in one writing system and in none needs naming, so a long list is not read.
        return new ReviewWordIdentity(Spellings(connection, transaction,
            "SELECT c.Word,MIN(c.WritingSystemId) FROM ReviewReportCases c WHERE c.ReportId=$report GROUP BY c.WordSort " +
            "HAVING MIN(c.WritingSystemId)=MAX(c.WritingSystemId) AND COUNT(c.WritingSystemId)<COUNT(*)",
            [("$report", report.Value)]));
    }

    // An indexed report keeps rows only for the cases that changed, so its word list needs the inputs, loaded once.
    private FrozenReviewInputs? DeltaInputs(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header) => !header.IsDeltaIndexed ? null
        : SparseReportHydrator.LoadInputs(_database, connection, transaction, header.TrialJobId)
            ?? throw new ReviewDetailUnavailableException();

    // One case's row by itself needs neither the other cases of its word nor the inputs.
    private ReviewWordRow ReadCaseRow(string project, ReviewReportId report, string caseKey)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var header = RequireDetail(connection, transaction, project, report);
        return ReadExactCase(connection, transaction, header, project, report, caseKey);
    }

    private ReviewWordRow ReadExactCase(SqliteConnection connection, SqliteTransaction transaction,
        SparseReportHydrator.DeltaHeader header, string project, ReviewReportId report, string caseKey)
    {
        var request = new ReviewPageRequest(project, report, "wordforms", Limit: 1);
        var page = ReadWords(connection, transaction, header, request, ReviewReportCursor.FilterDigest(request), null, caseKey);
        return page.Items.OfType<ReviewWordRow>().SingleOrDefault()
            ?? (header.IsDeltaIndexed ? SparseReportHydrator.TryBuildOmittedWordRow(
                _database, connection, transaction, header, project, report, caseKey) : null)
            ?? throw new KeyNotFoundException("The report case was not found.");
    }

    // Counted as the rows are read: the report's order puts the cases of one word next to each other.
    private static long CountWords(SqliteConnection connection, SqliteTransaction transaction, string filter,
        IReadOnlyList<(string, object?)> args, ReviewWordIdentity words)
    {
        using var command = PageCommand(connection, transaction,
            "SELECT c.Word,c.WritingSystemId FROM ReviewReportCases c WHERE c.ReportId=$report" + filter +
            " ORDER BY c.WordSort,c.WritingSystemSort", args.ToArray());
        using var reader = command.ExecuteReader();
        long count = 0;
        string? last = null;
        while (reader.Read())
        {
            var word = words.Of(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
            if (word != last) count++;
            last = word;
        }
        return count;
    }

    private static List<(string Word, string? WritingSystemId)> Spellings(SqliteConnection connection,
        SqliteTransaction transaction, string sql, IReadOnlyList<(string, object?)> args)
    {
        using var command = PageCommand(connection, transaction, sql, args.ToArray());
        using var reader = command.ExecuteReader();
        var spellings = new List<(string, string?)>();
        while (reader.Read()) spellings.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return spellings;
    }

    // Consecutive cases of one word become one row, and the returned cursor position is past all of them.
    private static string? AddWords(ReviewPageBuffer buffer, IEnumerable<(ReviewWordRow Row, string Anchor)> cases,
        ReviewWordIdentity words)
    {
        var held = new List<ReviewWordRow>();
        string? added = null, heldAnchor = null, heldWord = null;
        bool Flush()
        {
            if (held.Count == 0) return true;
            if (!buffer.TryAdd(OneRow(held))) return false;
            added = heldAnchor;
            held.Clear();
            return true;
        }
        foreach (var (row, anchor) in cases)
        {
            var word = words.Of(row.Word, row.WritingSystemId);
            if (word != heldWord && !Flush()) return added;
            held.Add(row);
            (heldWord, heldAnchor) = (word, anchor);
        }
        Flush();
        return added;
    }

    private static ReviewWordRow OneRow(IReadOnlyList<ReviewWordRow> cases)
    {
        if (cases.Count == 1) return cases[0];
        // A case that failed leads the row, so the row's own facts never hide it.
        var ordered = cases.OrderByDescending(item => item.FlagIds.Count > 0)
            .ThenByDescending(item => item.After.Completion != Completion.Complete)
            .ThenByDescending(item => item.After.ObservedReadingCount == 0).ToArray();
        return ordered[0] with
        {
            FlagIds = cases.SelectMany(item => item.FlagIds).Distinct().Order().ToArray(),
            Causes = cases.SelectMany(item => item.Causes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            SetIds = cases.SelectMany(item => item.SetIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            MembershipsTotal = cases.Sum(item => item.MembershipsTotal),
            ExpectationsTotal = cases.Sum(item => item.ExpectationsTotal),
            OtherCases = ordered.Skip(1).Select(item => new WordCase(item.CaseKey, item.Before, item.After,
                item.FlagIds, item.SetIds, item.Links)).ToArray(),
        };
    }
}
