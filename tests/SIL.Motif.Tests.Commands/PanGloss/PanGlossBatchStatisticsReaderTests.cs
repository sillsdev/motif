using Microsoft.Data.Sqlite;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PanGlossStatisticsMemoryCollection
{
    public const string Name = "PanGloss statistics process heap";
}

[Collection(PanGlossStatisticsMemoryCollection.Name)]
public sealed class PanGlossBatchStatisticsReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-pangloss-stats-" + Guid.NewGuid().ToString("N"));

    public PanGlossBatchStatisticsReaderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ReadsByIdentityAndKeepsLexicalSynthesisTime()
    {
        var path = Path.Combine(_root, "stats.sqlite");
        WriteCache(path);

        var result = PanGlossBatchStatisticsReader.Read(path, ["word"]);

        Assert.Equal(725_001L, result.Words["word"].ElapsedNs);
        var sameLabel = result.ObjectTimings.Where(row => row.Object == "Shared label").ToArray();
        Assert.Equal(3, sameLabel.Length);
        Assert.Equal(2, sameLabel.Select(row => row.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(sameLabel, row => row.Key ==
            "lex_entry:entry-a#00000000-0000-4000-8000-000000000001@Main");
        Assert.Contains(sameLabel, row => row.Key ==
            "lex_entry:entry-b#00000000-0000-4000-8000-000000000002@Main");
        Assert.All(sameLabel, row => Assert.Equal("authored", row.IdentityQuality));
        var synthesis = Assert.Single(sameLabel, row => row.Direction == "synthesis");
        Assert.Null(synthesis.Passes);
        Assert.Equal(130_000, synthesis.ElapsedNs);
        Assert.Equal(6, synthesis.Attempts);
        Assert.Equal("endo#", Assert.Single(result.ObjectTimings, row => row.Key == "endo#").Object);
    }

    [Fact]
    public void WordOnlyReadMatchesFullReadAndDoesNotRequireObjectTables()
    {
        var path = Path.Combine(_root, "words-only.sqlite");
        WriteCache(path);
        var expected = PanGlossBatchStatisticsReader.Read(path, ["word"]).Words;
        Assert.Equal(expected, PanGlossBatchStatisticsReader.ReadWords(path, ["word"]));
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE fact; DROP TABLE object;";
            command.ExecuteNonQuery();
        }
        Assert.Equal(expected, PanGlossBatchStatisticsReader.ReadWords(path, ["word"]));
        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadWords(path, ["missing"]));
        Assert.Throws<ArgumentException>(() => PanGlossBatchStatisticsReader.ReadWords(path, ["word", "word"]));
    }

    [Fact]
    public void BoundedGroupingMatchesFullRowsForDuplicateObjectIdentities()
    {
        var path = Path.Combine(_root, "duplicate-objects.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO object SELECT 4, key, kind, label, identity_quality FROM object WHERE object_id = 1;
                INSERT INTO fact VALUES (1, 4, 'analysis', 3, 200, 4);
                INSERT INTO fact VALUES (1, 1, 'analysis', 2, 300, 5);
                """;
            command.ExecuteNonQuery();
        }
        var full = PanGlossBatchStatisticsReader.Read(path, ["word"]);
        var bounded = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1);
        Assert.Equal(full.TotalObjectTimingRows, bounded.TotalObjectTimingRows);
        Assert.Equal(full.ObjectTimings, bounded.ObjectTimings);
        var aggregate = Assert.Single(bounded.Aggregates, row => row.Key.Contains("entry-a", StringComparison.Ordinal)
            && row.Direction == "analysis");
        Assert.Equal(9, aggregate.Attempts);
        Assert.Equal(9, aggregate.MaxAttempts);
        Assert.Equal(180_500, aggregate.ElapsedNs);
        Assert.Equal(180_500, aggregate.MaxElapsedNs);
        Assert.Equal(9, aggregate.ParserWork);
    }

    [Fact]
    public void ObjectAndUnattributedParserWorkReconcileToTheWordTotal()
    {
        var path = Path.Combine(_root, "work.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE word SET work = 19;
                UPDATE fact SET work_steps = 0;
                UPDATE fact SET work_steps = 12 WHERE object_id = 1 AND direction = 'analysis';
                INSERT INTO object VALUES (4, 'unattributed', 'unattributed', 'Unattributed', 'synthetic');
                INSERT INTO fact VALUES (1, 4, 'unattributed', 0, 0, 7);
                """;
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1);

        Assert.Equal(19, result.Words["word"].ParserWork);
        Assert.Equal(19, result.ObjectTimings.Sum(row => row.ParserWork));
        Assert.Equal(7, Assert.Single(result.ObjectTimings, row => row.Kind == "unattributed").ParserWork);
        Assert.Equal(12, Assert.Single(result.ObjectTimings,
            row => row.Key.Contains("entry-a", StringComparison.Ordinal) && row.Direction == "analysis").ParserWork);
    }

    [Fact]
    public void TheBoundedTotalsKeepParserWorkPerObjectAndDirectionWithNoWordDetail()
    {
        var path = Path.Combine(_root, "totals-work.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE word SET work = 19;
                UPDATE fact SET work_steps = 0;
                UPDATE fact SET work_steps = 12 WHERE object_id = 1 AND direction = 'analysis';
                UPDATE fact SET work_steps = 5 WHERE object_id = 1 AND direction = 'synthesis';
                INSERT INTO object VALUES (4, 'unattributed', 'unattributed', 'Unattributed', 'synthetic');
                INSERT INTO fact VALUES (1, 4, 'unattributed', 0, 0, 2);
                """;
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 0);

        Assert.Empty(result.ObjectTimings);
        Assert.Equal(19, result.Aggregates.Sum(row => row.ParserWork));
        Assert.Equal(12, Assert.Single(result.Aggregates, row => row.Key.Contains("entry-a", StringComparison.Ordinal) &&
            row.Direction == "analysis").ParserWork);
        Assert.Equal(2, Assert.Single(result.Aggregates, row => row.Kind == "unattributed").ParserWork);
    }

    [Fact]
    public void AnObjectTotalIsUnknownWhenAnyOfItsFactsRecordedNoWork()
    {
        var path = Path.Combine(_root, "partial-work.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE fact SET work_steps = 4 WHERE object_id = 1 AND direction = 'analysis';";
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 0);

        Assert.Equal(4, Assert.Single(result.Aggregates, row => row.Key.Contains("entry-a", StringComparison.Ordinal) &&
            row.Direction == "analysis").ParserWork);
        Assert.Null(Assert.Single(result.Aggregates, row => row.Key.Contains("entry-b", StringComparison.Ordinal)).ParserWork);
    }

    [Fact]
    public void ReadsTheSyntheticParserRowsWithWorkAndTimeButNoAttempts()
    {
        var path = Path.Combine(_root, "parser-rows.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO object VALUES (4, 'parser:surface_match', 'parser', 'parser: surface_match', 'synthetic');
                INSERT INTO fact VALUES (1, 4, 'synthesis', 0, 4146, 15);
                """;
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.Read(path, ["word"]);

        var parser = Assert.Single(result.ObjectTimings, row => row.Kind == "parser");
        Assert.Null(parser.Attempts);
        Assert.Equal(4146, parser.ElapsedNs);
        Assert.Equal(15, parser.ParserWork);
        var bounded = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1);
        Assert.Single(bounded.ObjectTimings, row => row.Kind == "parser");
        // Object time is 180000 + 220000 + 130000 + 1000 from the base cache, plus the parser row's 4146.
        Assert.Equal(535_146, bounded.AttributedNs);
        Assert.Equal(725_001 - 535_146, bounded.UnattributedNs);
        Assert.Equal(0, bounded.OverrunNs);
    }

    [Theory]
    [InlineData("'parser:surface_match', 'parser', 'parser: surface_match', 'authored'", "synthesis", 0, 4146)]
    [InlineData("'surface_match', 'parser', 'parser: surface_match', 'synthetic'", "synthesis", 0, 4146)]
    [InlineData("'parser:surface_match', 'parser', 'parser: surface_match', 'synthetic'", "synthesis", 3, 4146)]
    [InlineData("'parser:surface_match', 'parser', 'parser: surface_match', 'synthetic'", "synthesis", 0, -1)]
    [InlineData("'parser:surface_match', 'parser', 'parser: surface_match', 'synthetic'", "unattributed", 0, 4146)]
    public void RefusesAMalformedParserRow(string objectColumns, string direction, int attempts, int selfTimeNs)
    {
        var path = Path.Combine(_root, "bad-parser-row.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                INSERT INTO object VALUES (4, {objectColumns});
                INSERT INTO fact VALUES (1, 4, '{direction}', {attempts}, {selfTimeNs}, 15);
                """;
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.Read(path, ["word"]));
        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1));
    }

    [Fact]
    public void KeepsTheFirstRowsInQueryOrderAndCountsTheRestWhenCapped()
    {
        var path = Path.Combine(_root, "capped.sqlite");
        WriteCache(path);
        var all = PanGlossBatchStatisticsReader.Read(path, ["word"]);
        Assert.False(all.Truncated);
        Assert.True(all.ObjectTimings.Count > 2);

        var capped = PanGlossBatchStatisticsReader.Read(path, ["word"], row => row, 2);

        Assert.True(capped.Truncated);
        Assert.Equal(all.ObjectTimings.Count, capped.TotalObjectTimingRows);
        Assert.Equal(all.ObjectTimings.Take(2), capped.ObjectTimings);
    }

    [Fact]
    public void TheDetailStopsAtTheFirstWordWhoseRowsExceedTheBudgetAndSaysSo()
    {
        var path = Path.Combine(_root, "row-budget.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO word VALUES (2, 'slow', 900000, 3, 0, NULL); " +
                "INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns) VALUES " +
                "(2, 1, 'analysis', 7, 400000), (2, 2, 'analysis', 1, 10);";
            command.ExecuteNonQuery();
        }

        var cut = PanGlossBatchStatisticsReader.ReadBounded(path, ["word", "slow"], 10, detailRowBudget: 4);
        var whole = PanGlossBatchStatisticsReader.ReadBounded(path, ["word", "slow"], 10, detailRowBudget: 6);

        Assert.True(cut.DetailTruncatedByRows);
        Assert.False(cut.DetailComplete);
        Assert.Equal(1, cut.DetailWordCount);
        Assert.Equal(4, cut.DetailRowBudget);
        Assert.Equal(2, cut.ObjectTimings.Count);
        Assert.All(cut.ObjectTimings, row => Assert.Equal("slow", row.Word));
        Assert.Equal(whole.TotalObjectTimingRows, cut.TotalObjectTimingRows);
        Assert.Equal(whole.Aggregates, cut.Aggregates);
        Assert.False(whole.DetailTruncatedByRows);
        Assert.True(whole.DetailComplete);
        Assert.Equal(6, whole.ObjectTimings.Count);
    }

    [Fact]
    public void ACacheWithManyObjectsPerWordKeepsNoMoreRowsThanTheBudgetAndKeepsExactTotals()
    {
        const int words = 200, objects = 400, budget = 25_000;
        var path = Path.Combine(_root, "scale.sqlite");
        WriteScaleCache(path, words, objects);
        var expectedWords = Enumerable.Range(1, words).Select(index => "w" + index).ToArray();

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, expectedWords, detailWordLimit: 2000, budget);
        var whole = PanGlossBatchStatisticsReader.ReadBounded(path, expectedWords, detailWordLimit: 2000, int.MaxValue);

        Assert.Equal(words * objects, result.TotalObjectTimingRows);
        Assert.True(result.DetailTruncatedByRows);
        Assert.Equal(budget / objects, result.DetailWordCount);
        Assert.Equal(result.DetailWordCount * objects, result.ObjectTimings.Count);
        Assert.Equal(objects, result.Aggregates.Count);
        Assert.All(result.Aggregates, aggregate => Assert.Equal(words, aggregate.WordsTouched));
        // Sizing the result's own rows, not process-wide heap, keeps other tests from moving the ratio.
        Assert.Equal(words * objects, whole.ObjectTimings.Count);
        var kept = RetainedBytes(result.ObjectTimings);
        var wholeKept = RetainedBytes(whole.ObjectTimings);
        Assert.True(kept < wholeKept * 0.6, $"kept {kept:N0} bytes against {wholeKept:N0} for every row");
        Assert.True(result.ObjectTimings.Select(row => row.Key).Distinct(ReferenceEqualityComparer.Instance).Count() <= objects);
    }

    // Counts a fixed record cost per row plus each distinct string instance once.
    private static long RetainedBytes(IReadOnlyList<PanGlossObjectTiming> rows)
    {
        const long recordBytes = 96;
        var strings = new HashSet<string>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            strings.Add(row.Kind);
            strings.Add(row.Key);
            strings.Add(row.IdentityQuality);
            strings.Add(row.Direction);
            strings.Add(row.Object);
            strings.Add(row.Word);
        }

        return rows.Count * recordBytes + strings.Sum(text => 22L + 2L * text.Length);
    }

    [Fact]
    public void KeepsTheSlowestWordsAndAggregatesEveryWord()
    {
        var path = Path.Combine(_root, "bounded.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO word VALUES (2, 'slow', 900000, 3, 0, NULL); " +
                "INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns) VALUES (2, 1, 'analysis', 7, 400000);";
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word", "slow"], 1);

        Assert.Equal(1, result.DetailWordCount);
        Assert.False(result.DetailComplete);
        Assert.All(result.ObjectTimings, row => Assert.Equal("slow", row.Word));
        var aggregate = Assert.Single(result.Aggregates, row => row.Key.Contains("entry-a", StringComparison.Ordinal) &&
            row.Direction == "analysis");
        Assert.Equal(11, aggregate.Attempts);
        Assert.Equal(7, aggregate.MaxAttempts);
        Assert.Equal(580_000, aggregate.ElapsedNs);
        Assert.Equal(2, aggregate.WordsTouched);
    }

    [Fact]
    public void BoundedDetailRanksWorkAboveElapsedTime()
    {
        var path = Path.Combine(_root, "work-ranking.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE word SET work = 100 WHERE word_id = 1; " +
                "INSERT INTO word VALUES (2, 'slow', 900000, 3, 0, 1); " +
                "INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns) VALUES (2, 1, 'analysis', 7, 400000);";
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word", "slow"], 1);
        Assert.NotEmpty(result.ObjectTimings);
        Assert.All(result.ObjectTimings, row => Assert.Equal("word", row.Word));
    }

    [Fact]
    public void BoundedTotalsCombineAliasesBeforeTakingPerWordMaxima()
    {
        var path = Path.Combine(_root, "aliases.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO object VALUES
                    (4, 'ABCDEFAB-0000-4000-8000-000000000001', 'morph_rule', 'First', 'authored'),
                    (5, 'abcdefab-0000-4000-8000-000000000001', 'morph_rule', 'Second', 'authored');
                INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns) VALUES (1, 4, 'analysis', 3, 200), (1, 5, 'analysis', 4, 300);
                """;
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 0);

        Assert.False(result.DetailComplete);
        Assert.Empty(result.ObjectTimings);
        var aggregate = Assert.Single(result.Aggregates, row => row.Key == "abcdefab-0000-4000-8000-000000000001");
        Assert.Equal(7, aggregate.Attempts);
        Assert.Equal(7, aggregate.MaxAttempts);
        Assert.Equal(500, aggregate.MaxElapsedNs);
        Assert.Equal(1, aggregate.WordsTouched);
    }

    [Fact]
    public void ZeroWorkDoesNotCreateRecordedObjectTime()
    {
        var path = Path.Combine(_root, "zero.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE fact SET attempts = 0, self_time_ns = 0;";
            command.ExecuteNonQuery();
        }

        var result = PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 0);

        Assert.Null(result.AttributedNs);
        Assert.Null(result.UnattributedNs);
        Assert.All(result.Aggregates, row => Assert.Equal(0, row.WordsTouched));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(14)]
    public void RefusesAnUnsupportedCacheVersion(int version)
    {
        var path = Path.Combine(_root, "wrong-version.sqlite");
        WriteCache(path, version);

        var error = Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.Read(path, ["word"]));

        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadWords(path, ["word"]));
        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1));
        Assert.Contains($"schema version {version}", error.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(9)]
    public void RefusesAStoredCounterSemanticsVersionThatDiffersFromThePin(int semantics)
    {
        var path = Path.Combine(_root, "wrong-semantics.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE run SET counter_semantics = $semantics";
            command.Parameters.AddWithValue("$semantics", semantics);
            command.ExecuteNonQuery();
        }

        var error = Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.Read(path, ["word"]));
        Assert.Contains($"counter semantics {semantics}", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1));
    }

    [Theory]
    [InlineData("DELETE FROM run")]
    [InlineData("INSERT INTO run VALUES (7)")]
    [InlineData("DROP TABLE run")]
    public void RefusesMissingOrMixedCounterSemantics(string mutation)
    {
        var path = Path.Combine(_root, "invalid-semantics.sqlite");
        WriteCache(path);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = mutation;
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.Read(path, ["word"]));
        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadBounded(path, ["word"], 1));
        Assert.Throws<InvalidDataException>(() => PanGlossBatchStatisticsReader.ReadWords(path, ["word"]));
    }

    private static void WriteScaleCache(string path, int words, int objects)
    {
        WriteCache(path);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM fact; DELETE FROM object; DELETE FROM word;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Math.Max(words, objects)})
            INSERT INTO word SELECT i, 'w' || i, 1000 + i, 1, 1, NULL FROM n WHERE i <= {words};
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {objects})
            INSERT INTO object SELECT i, 'lex_entry:e' || i || '#00000000-0000-4000-8000-000000000000@Main',
                'lex_entry', 'Entry ' || i, 'authored' FROM n;
            INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns)
                SELECT w.word_id, o.object_id, 'analysis', 1, 10 FROM word w CROSS JOIN object o;
            """;
        command.ExecuteNonQuery();
    }

    private static void WriteCache(string path, int version = PanGlossInterfaceVersions.StatsCacheVersion)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE cache_identity (cache_id INTEGER PRIMARY KEY, schema_version INTEGER NOT NULL);
            CREATE TABLE run (counter_semantics INTEGER NOT NULL);
            INSERT INTO run VALUES (8);
            CREATE TABLE word (
                word_id INTEGER PRIMARY KEY,
                form TEXT NOT NULL,
                elapsed_ns INTEGER NOT NULL,
                attempts INTEGER NOT NULL,
                passes INTEGER NOT NULL,
                work INTEGER);
            CREATE TABLE object (
                object_id INTEGER PRIMARY KEY,
                key TEXT NOT NULL,
                kind TEXT NOT NULL,
                label TEXT NOT NULL,
                identity_quality TEXT NOT NULL);
            CREATE TABLE fact (
                word_id INTEGER NOT NULL,
                object_id INTEGER NOT NULL,
                direction TEXT NOT NULL,
                attempts INTEGER NOT NULL,
                self_time_ns INTEGER, work_steps INTEGER);
            INSERT INTO cache_identity VALUES (1, $version);
            INSERT INTO word VALUES (1, 'word', 725001, 11, 2, NULL);
            INSERT INTO object VALUES
                (1, 'lex_entry:entry-a#00000000-0000-4000-8000-000000000001@Main', 'lex_entry', 'Shared label', 'authored'),
                (2, 'lex_entry:entry-b#00000000-0000-4000-8000-000000000002@Main', 'lex_entry', 'Shared label', 'authored'),
                (3, 'endo#', 'morph_rule', '', 'authored');
            INSERT INTO fact (word_id, object_id, direction, attempts, self_time_ns) VALUES
                (1, 1, 'analysis', 4, 180000),
                (1, 2, 'analysis', 5, 220000),
                (1, 1, 'synthesis', 6, 130000),
                (1, 3, 'analysis', 2, 1000);
            """;
        command.Parameters.AddWithValue("$version", version);
        command.ExecuteNonQuery();
    }
}
