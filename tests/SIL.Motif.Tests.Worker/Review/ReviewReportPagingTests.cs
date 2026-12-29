using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;
using WordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Tests.Worker.Review;

public sealed class ReviewReportPagingTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-review-store-");
    private readonly MotifDatabase _database;
    private readonly ReviewReportRepository _repository;
    private readonly CanonicalId _proposal = CanonicalId.Mint("proposal/");

    public ReviewReportPagingTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
        command.Parameters.AddWithValue("$id", _proposal.Value);
        command.ExecuteNonQuery();
        _repository = new ReviewReportRepository(_database);
    }

    [Fact]
    public async Task UnchangedWordsAndAllMembershipsAreAddressable()
    {
        var cases = Enumerable.Range(0, 4).Select(i => Sample(i, 2)).ToArray();
        var id = await Publish("all", cases);
        var words = _repository.ReadPage(Request(id));
        Assert.Equal(4, words.TotalMatching);
        Assert.Equal(4, words.Items.Count);
        var tokens = _repository.ReadPage(Request(id) with { Section = "sampled-tokens" });
        Assert.Equal(8, tokens.TotalMatching);
        Assert.All(tokens.Items, row => Assert.IsType<TokenRow>(row));
    }

    [Fact]
    public async Task FailureSamplesPrioritizeWeightThenMembershipCount()
    {
        var low = Sample(0, 1);
        var many = Sample(1, 2);
        var heavy = Sample(2, 1) with
        {
            Memberships = [new ReviewMembership("set", "heavy", "sampled-tokens", 9, null, null, [])]
        };
        var id = await Publish("failure-order", low, many, heavy);
        var samples = _repository.ReadFailureSamples(Request(id), 3);
        Assert.Equal(new[] { "case-0002", "case-0001", "case-0000" }, samples.Select(row => row.CaseKey));
    }

    [Fact]
    public void SampledPositionQueryWorkGrowsLinearlyForRepeatedPositions()
    {
        long Operations(int count)
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    CREATE TABLE ReviewReportCases(ReportId TEXT,CaseKey TEXT,WordKey TEXT,FactsJson TEXT,PRIMARY KEY(ReportId,CaseKey));
                    CREATE TABLE ReviewReportMemberships(ReportId TEXT,CaseKey TEXT,Ordinal INTEGER,SetId TEXT,Role TEXT,CellId TEXT,VariantId TEXT,FactsJson TEXT,PRIMARY KEY(ReportId,CaseKey,Ordinal));
                    CREATE INDEX IX_ReviewReportMemberships_Cell ON ReviewReportMemberships(ReportId,Role,SetId,CellId,CaseKey,Ordinal);
                    INSERT INTO ReviewReportCases VALUES('report','case','key','{}');
                    """;
                command.ExecuteNonQuery();
                command.CommandText = """INSERT INTO ReviewReportMemberships VALUES('report','case',$ordinal,'set','sampled-tokens',NULL,NULL,'{"weight":1}');""";
                var ordinal = command.Parameters.Add("$ordinal", SqliteType.Integer);
                for (var i = 0; i < count; i++) { ordinal.Value = i; command.ExecuteNonQuery(); }
            }
            long operations = 0;
            SQLitePCL.delegate_progress progress = _ => { operations++; return 0; };
            SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 1, progress, null);
            using (var query = connection.CreateCommand())
            {
                query.CommandText = ReviewReportRepository.SampledPositionQuery("", false);
                query.Parameters.AddWithValue("$report", "report");
                query.Parameters.AddWithValue("$case", DBNull.Value);
                query.Parameters.AddWithValue("$weight", 0);
                query.Parameters.AddWithValue("$ordinal", -1);
                query.Parameters.AddWithValue("$limit", 6);
                using var reader = query.ExecuteReader();
                var returned = 0;
                while (reader.Read()) returned++;
                Assert.Equal(6, returned);
            }
            SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 0, null, null);
            GC.KeepAlive(progress);
            return operations;
        }
        var small = Operations(200);
        var medium = Operations(400);
        var large = Operations(800);
        Assert.InRange(medium / (double)small, 1.8, 2.2);
        Assert.InRange(large / (double)medium, 1.8, 2.2);
    }

    [Fact]
    public async Task RepeatedSampledPositionsContinueAcrossPagesInWeightOrder()
    {
        var heavy = Sample(0, 8) with { Memberships = Enumerable.Range(0, 8)
            .Select(i => new ReviewMembership("set", "heavy-" + i, "sampled-tokens", 100, null, null, [])).ToArray() };
        var light = Sample(1, 1) with { Memberships = [new ReviewMembership("set", "light", "sampled-tokens", 450, null, null, [])] };
        var id = await Publish("sample-continuation", heavy, light);
        var rows = new List<TokenRow>();
        string? cursor = null;
        do
        {
            var page = _repository.ReadPage(Request(id) with { Section = "sampled-tokens", Limit = 3, Cursor = cursor });
            rows.AddRange(page.Items.Cast<TokenRow>());
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(9, rows.Count);
        Assert.All(rows.Take(8), row => Assert.StartsWith("heavy-", row.CaseId));
        Assert.Equal("light", rows[^1].CaseId);
        Assert.Equal(9, rows.Select(row => row.CaseId).Distinct().Count());
    }

    [Fact]
    public async Task RetainedSectionRowsAndEmptySectionsAreAddressable()
    {
        var effect = new EffectRow("operation", "change", new ReadTarget(TargetKind.Resource, "detail", "motif://detail", null, null));
        var publication = Publication("sections") with
        {
            AvailableSections = ["effects", "warnings"],
            SectionItems = SectionRows(new ReviewSectionItem("effects", effect))
        };
        var id = await _repository.PublishAsync(publication, Cases(Sample(0, 0)), CancellationToken.None);
        var effects = _repository.ReadPage(Request(id) with { Section = "effects" });
        Assert.Equal("operation", Assert.IsType<EffectRow>(Assert.Single(effects.Items)).OperationId);
        var warnings = _repository.ReadPage(Request(id) with { Section = "warnings" });
        Assert.Equal(ListAvailability.Complete, warnings.ListAvailability);
        Assert.Empty(warnings.Items);
        Assert.Throws<ReviewDetailUnavailableException>(() => _repository.ReadPage(Request(id) with { Section = "parsimony" }));
    }

    private static async IAsyncEnumerable<ReviewSectionItem> SectionRows(params ReviewSectionItem[] items)
    {
        foreach (var item in items) { yield return item; await Task.Yield(); }
    }

    [Fact]
    public async Task OversizedSectionRowReturnsAnIdentifiableStub()
    {
        var effect = new EffectRow("operation", new string('x', 220_000),
            new ReadTarget(TargetKind.Resource, "detail", "motif://detail", null, null));
        var publication = Publication("large-effect") with
        {
            AvailableSections = ["effects"], SectionItems = SectionRows(new ReviewSectionItem("effects", effect))
        };
        var id = await _repository.PublishAsync(publication, Cases(Sample(0, 0)), CancellationToken.None);
        var page = _repository.ReadPage(Request(id) with { Section = "effects" });
        var row = Assert.IsType<EffectRow>(Assert.Single(page.Items));
        Assert.Equal("operation", row.OperationId);
        Assert.Equal("motif://detail", row.Detail.Uri);
        Assert.Equal(ListAvailability.Partial, page.ListAvailability);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(page, ReviewJson.Options).Length <= 192 * 1024);
    }

    [Fact]
    public async Task ParadigmCellCombinesEveryVariant()
    {
        var first = Sample(0, 0) with
        {
            Memberships = [new ReviewMembership("paradigm", "one", "paradigm-cells", 1, "cell", "one", ["e1"]) { LexemeId = "lexeme" }],
            Before = new ReviewCaseSideFacts(Completion.Complete, false, [], [], ["e1"], []),
            After = new ReviewCaseSideFacts(Completion.Complete, false, [], [], ["e1"], [])
        };
        var second = Sample(1, 0) with
        {
            Memberships = [new ReviewMembership("paradigm", "two", "paradigm-cells", 1, "cell", "two", ["e2"]) { LexemeId = "lexeme" }],
            Before = new ReviewCaseSideFacts(Completion.Complete, true, [], ["e2"], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, false, [], [], ["e2"], [])
        };
        var id = await Publish("cell", first, second);
        var page = _repository.ReadPage(Request(id) with { Section = "paradigm-cells" });
        var row = Assert.IsType<CellRow>(Assert.Single(page.Items));
        Assert.Equal(2, row.VariantCount);
        Assert.Equal(CellOutcome.Covered, row.Before);
        Assert.Equal(CellOutcome.Uncovered, row.After);
    }

    [Fact]
    public async Task WordOrderUsesNormalizedOrdinalKeysAcrossPages()
    {
        var cases = new[] { Sample(0, 0) with { Word = "\uE000" }, Sample(1, 0) with { Word = "\U00010000" },
            Sample(2, 0) with { Word = "\u00E9" }, Sample(3, 0) with { Word = "e\u0301" } };
        var id = await Publish("ordinal", cases);
        var actual = new List<string>();
        string? cursor = null;
        do
        {
            var page = _repository.ReadPage(Request(id) with { Limit = 1, Cursor = cursor });
            actual.Add(Assert.IsType<WordRow>(Assert.Single(page.Items)).Word);
            cursor = page.NextCursor;
        } while (cursor is not null);
        // The two forms of e-acute are one word, listed once under the first case's spelling.
        var expected = cases.GroupBy(item => item.Word.Normalize(NormalizationForm.FormD), StringComparer.Ordinal)
            .OrderBy(word => word.Key, StringComparer.Ordinal)
            .Select(word => word.OrderBy(item => item.CaseKey, StringComparer.Ordinal).First().Word);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task EveryCellVariantHasAChildPage()
    {
        var cases = Enumerable.Range(0, 23).Select(i => Sample(i, 0) with
        {
            Memberships = [new ReviewMembership("paradigm", "case-" + i, "paradigm-cells", 1,
                "cell", "variant-" + i, []) { LexemeId = "lexeme" }]
        }).ToArray();
        var id = await Publish("variants", cases);
        var first = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "variants", "cell", null, 10) { SetId = "paradigm" });
        var second = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "variants", "cell", first.NextCursor, 20) { SetId = "paradigm" });
        Assert.Equal(10, first.Returned);
        Assert.Equal(13, second.Returned);
        Assert.Equal(23, first.Items.Concat(second.Items).Cast<WordRow>().Select(row => row.CaseKey).Distinct().Count());
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task ControlMembershipsRemainDistinctForOneWord()
    {
        var item = Sample(0, 0) with { Memberships = [
            new ReviewMembership("a", "case-a", "reference", 1, null, null, []),
            new ReviewMembership("b", "case-b", "regression", 1, null, null, [])] };
        var id = await Publish("controls", item);
        var page = _repository.ReadPage(Request(id) with { Section = "controls" });
        Assert.Equal(2, page.TotalMatching);
        Assert.Equal(new[] { "a", "b" }, page.Items.Cast<WordRow>().Select(row => Assert.Single(row.SetIds)));
    }

    [Fact]
    public async Task MoreThanOneHundredFailuresAreAllReachable()
    {
        var id = await Publish("many", Enumerable.Range(0, 150).Select(i => Sample(i, 0) with { NewNoParse = true }).ToArray());
        var seen = new HashSet<string>();
        string? cursor = null;
        do
        {
            var page = _repository.ReadPage(Request(id) with { Cursor = cursor, Limit = 37 });
            foreach (var item in page.Items) Assert.True(seen.Add(Assert.IsType<WordRow>(item).CaseKey));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(150, seen.Count);
    }

    [Fact]
    public async Task OneWordWithMoreThanTenPlacesHasCompleteChildPages()
    {
        var id = await Publish("places", Sample(0, 23));
        var first = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "memberships", "case-0000", null, 10));
        var second = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "memberships", "case-0000", first.NextCursor, 20));
        Assert.Equal(10, first.Returned);
        Assert.Equal(13, second.Returned);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task CursorBindsProjectReportSectionAndFilters()
    {
        var first = await Publish("cursor-a", Sample(0, 2), Sample(1, 2));
        var second = await Publish("cursor-b", Sample(0, 2), Sample(1, 2));
        var cursor = _repository.ReadPage(Request(first) with { Limit = 1 }).NextCursor;
        Assert.NotNull(cursor);
        Assert.Throws<ReviewCursorInvalidException>(() => _repository.ReadPage(Request(first) with { Cursor = cursor, ProjectKey = "other" }));
        Assert.Throws<ReviewCursorInvalidException>(() => _repository.ReadPage(Request(second) with { Cursor = cursor }));
        Assert.Throws<ReviewCursorInvalidException>(() => _repository.ReadPage(Request(first) with { Cursor = cursor, Section = "sampled-tokens" }));
        Assert.Throws<ReviewCursorInvalidException>(() => _repository.ReadPage(Request(first) with { Cursor = cursor, Filter = "changed" }));
    }

    [Fact]
    public async Task SetAndOutcomeFiltersSelectExactMemberships()
    {
        var item = Sample(0, 0) with
        {
            NewNoParse = true, Changed = true, Flags = [ReviewFlagId.NewWordFailures],
            Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, false, [], [], [], []),
            Memberships = [
                new ReviewMembership("a", "a-case", "sampled-tokens", 1, null, null, []) { OccurrenceId = "a-place" },
                new ReviewMembership("b", "b-case", "sampled-tokens", 1, null, null, []) { OccurrenceId = "b-place" }]
        };
        var id = await Publish("filters", item);
        var page = _repository.ReadPage(Request(id) with { Section = "sampled-tokens", Set = "a", Outcome = "no-parse",
            Flag = ReviewFlagId.NewWordFailures, Filter = "changed" });
        Assert.Equal(2, page.TotalInSection);
        Assert.Equal(1, page.TotalMatching);
        Assert.Equal("a-place", Assert.IsType<TokenRow>(Assert.Single(page.Items)).OccurrenceId);
    }

    [Fact]
    public async Task UnknownChangeIsNeitherChangedNorUnchanged()
    {
        var id = await Publish("change-filter", Sample(0, 0) with { Changed = true },
            Sample(1, 0) with { Changed = false }, Sample(2, 0));
        var changed = _repository.ReadPage(Request(id) with { Filter = "changed" });
        var unchanged = _repository.ReadPage(Request(id) with { Filter = "unchanged" });
        Assert.Equal("case-0000", Assert.IsType<WordRow>(Assert.Single(changed.Items)).CaseKey);
        Assert.Equal("case-0001", Assert.IsType<WordRow>(Assert.Single(unchanged.Items)).CaseKey);
        Assert.Equal(3, changed.TotalInSection);
        Assert.Equal(3, unchanged.TotalInSection);
    }

    [Fact]
    public async Task MalformedChildCursorIsRejected()
    {
        var id = await Publish("bad-child", Sample(0, 0) with { Readings = [] });
        var cursor = ReviewReportCursor.Encode(new(1, "project", id.Value, "readings", "children-v1", 1,
            "not-an-ordinal", "readings", "case-0000"));
        Assert.Throws<ReviewCursorInvalidException>(() => _repository.ReadChildren(
            new ReviewChildPageRequest("project", id, "readings", "case-0000", cursor)));
    }

    [Fact]
    public async Task MissingReadingEvidenceIsUnavailable()
    {
        var id = await Publish("missing-readings", Sample(0, 0));
        var page = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "readings", "case-0000"));
        Assert.Equal(ListAvailability.Unavailable, page.ListAvailability);
        Assert.Null(page.TotalMatching);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task NewReportsDoNotChangeOldPages()
    {
        var id = await Publish("old", Sample(0, 0), Sample(1, 0));
        var before = JsonSerializer.Serialize(_repository.ReadPage(Request(id)), ReviewJson.Options);
        await Publish("new", Sample(2, 0));
        Assert.Equal(before, JsonSerializer.Serialize(_repository.ReadPage(Request(id)), ReviewJson.Options));
    }

    [Fact]
    public async Task OversizedReadingListReturnsStubThenCompleteChildren()
    {
        var many = Enumerable.Range(0, 300).Select(i => new ReadingRow("reading-" + i, Side.Before,
            IdentityState.Exact, [], true, [], [])).ToArray();
        var id = await Publish("children", Sample(0, 0) with { Readings = many });
        var page = _repository.ReadPage(Request(id));
        var row = Assert.IsType<WordRow>(Assert.Single(page.Items));
        Assert.Equal("case-0000", row.CaseKey);
        Assert.Equal(300, row.Before.ObservedReadingCount);
        Assert.Equal(0, row.After.ObservedReadingCount);
        var child = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "readings", row.CaseKey, null, 200));
        Assert.Equal(200, child.Returned);
        Assert.Equal(ListAvailability.Complete, child.ListAvailability);
        Assert.NotNull(child.NextCursor);
        var remainder = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "readings", row.CaseKey, child.NextCursor, 200));
        Assert.Equal(100, remainder.Returned);
    }

    [Fact]
    public async Task OversizedReadingSignatureFallsBackToTheDigestWithinThePageBound()
    {
        var features = Enumerable.Range(0, 3600).Select(i => new ReadingFeatureValue(ReadingFeatureRole.Stem,
            [ReadingSignatureFixture.Id(1000 + i)], [ReadingSignatureFixture.Id(5000 + i)])).ToArray();
        var signature = new ReadingSignature([new ReadingMorpheme(ReadingSignatureFixture.StemEntryId, null, [],
            ReadingSenseStatus.Unresolved, ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null,
            [.. features])]);
        var circumfix = ReadingSignatureFixture.Id(7).ToString();
        var half = new Morph(ReadingSignatureFixture.Id(8).ToString(), circumfix, [], "da", "CIRC");
        var stem = new Morph(ReadingSignatureFixture.Id(5).ToString(), ReadingSignatureFixture.StemMsaId.ToString(), [], "tat", "do");
        IReadOnlyList<Morph> morphs = [half, stem, half with { FormId = ReadingSignatureFixture.Id(9).ToString(), Form = "at" }];
        IReadOnlyList<Morph> doubled = [half, half, stem, morphs[2], morphs[2]];
        var reading = new ReadingRow(signature.Id, Side.Before, IdentityState.Exact, morphs, true, [], [])
            { Signature = signature, Occurrences = [doubled] };
        Assert.True(JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(reading, ReviewJson.Options).Length > 192 * 1024);
        var id = await Publish("large-signature", Sample(0, 0) with { Readings = [reading] });
        var child = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "readings", "case-0000", null, 200));
        var row = Assert.IsType<ReadingRow>(Assert.Single(child.Items));
        Assert.Equal(signature.Id, row.IdentityDigest);
        Assert.Equal(IdentityState.Exact, row.IdentityState);
        Assert.Null(row.Signature);
        Assert.Null(row.Occurrences);
        Assert.Equal(ListAvailability.Partial, child.ListAvailability);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(child, ReviewJson.Options).Length <= 192 * 1024);
    }

    [Fact]
    public async Task FrozenExpectationsAndSourcesHaveTypedChildPages()
    {
        var morphology = new ApprovedMorphology([new ApprovedMorph("11111111-1111-1111-1111-111111111111",
            "22222222-2222-2222-2222-222222222222", null, [])]);
        var assertion = new ReviewAssertion("expected", "identity", morphology, ReferenceAuthority.Human,
            "actor", "revision", true, false, true, ["source"]);
        var source = new SourceRow("source", "citation", "line", null, false, "actor");
        var item = Sample(0, 0) with
        {
            Assertions = [assertion], Sources = [source],
            Before = new ReviewCaseSideFacts(Completion.Complete, true, [], ["expected"], [], []),
            After = new ReviewCaseSideFacts(Completion.Complete, false, [], [], ["expected"], [])
        };
        var id = await Publish("witnesses", item);
        var word = Assert.IsType<WordRow>(Assert.Single(_repository.ReadPage(Request(id)).Items));
        Assert.Equal(1, word.ExpectationsTotal);
        Assert.Equal(1, word.Before.ApprovedMatched);
        Assert.Equal(1, word.After.ApprovedMissing);
        var expectation = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "expectations", item.CaseKey));
        var row = Assert.IsType<ExpectationRow>(Assert.Single(expectation.Items));
        Assert.Equal(ExpectationOutcome.Matched, row.Before);
        Assert.Equal(ExpectationOutcome.Missing, row.After);
        var sources = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "sources", item.CaseKey));
        Assert.Equal("citation", Assert.IsType<SourceRow>(Assert.Single(sources.Items)).Citation);
        Assert.Equal(ListAvailability.Complete, sources.ListAvailability);
    }

    [Fact]
    public async Task IneligibleContextualNegativeRemainsAnUnknownAttributedExpectation()
    {
        var assertion = new ReviewAssertion("negative", "", null, ReferenceAuthority.Human,
            "actor", "revision", false, true, false, ["source"]) { Context = "context" };
        var item = Sample(0, 0) with { Assertions = [assertion] };
        var id = await Publish("context", item);
        var page = _repository.ReadChildren(new ReviewChildPageRequest("project", id, "expectations", item.CaseKey));
        var row = Assert.IsType<ExpectationRow>(Assert.Single(page.Items));
        Assert.Equal("actor", row.ActorId);
        Assert.Equal(new[] { "source" }, row.SourceRefs);
        Assert.Equal(ExpectationOutcome.Unknown, row.Before);
        Assert.Equal(ExpectationOutcome.Unknown, row.After);
    }

    [Fact]
    public async Task LargeStreamReadsOnlyOneBoundedPage()
    {
        var id = await _repository.PublishAsync(Publication("large") with { EstimatedDetailBytes = 50_000_000 },
            LargeCases(), CancellationToken.None);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var page = _repository.ReadPage(Request(id) with { Limit = 10 });
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(10, page.Returned);
        Assert.Equal(5_000, page.TotalMatching);
        Assert.NotNull(page.NextCursor);
        Assert.True(allocated < 4_000_000, $"A ten-row read allocated {allocated} bytes.");
    }

    private static async IAsyncEnumerable<ReviewCaseDelta> LargeCases()
    {
        for (var i = 0; i < 5_000; i++)
        {
            yield return Sample(i, 0);
            if (i % 128 == 0) await Task.Yield();
        }
    }

    [Fact]
    public async Task DamagedReadingIsNeverSubstituted()
    {
        var reading = new ReadingRow("identity", Side.Before, IdentityState.Exact, [], true, [], []);
        var id = await Publish("damaged", Sample(0, 0) with { Readings = [reading] });
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE AssessmentWordPayloads SET Payload = X'00010203' WHERE Hash IN (SELECT PayloadHash FROM ReviewReportEvents WHERE ReportId = $id AND PayloadHash IS NOT NULL);";
            command.Parameters.AddWithValue("$id", id.Value);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.Throws<InvalidDataException>(() => _repository.ReadChildren(new ReviewChildPageRequest("project", id, "readings", "case-0000")));
    }

    [Fact]
    public async Task DeferReleasesReadingArtifacts()
    {
        var reading = new ReadingRow("identity", Side.Before, IdentityState.Exact, [], true, [], []);
        var id = await Publish("release", Sample(0, 0) with { Readings = [reading] });
        Assert.Equal(1L, ScalarCount("SELECT COUNT(*) FROM AssessmentWordPayloads;"));
        new ProposalRepository(_database).SetStatus(_proposal, "deferred", null);
        Assert.Equal(0L, ScalarCount("SELECT COUNT(*) FROM AssessmentWordPayloads;"));
        Assert.Throws<ReviewDetailUnavailableException>(() => _repository.ReadPage(Request(id)));
    }

    [Fact]
    public async Task FinalizeAndDeclineReleasesArtifactsOnlyAfterSuccessfulMove()
    {
        var reading = new ReadingRow("identity", Side.Before, IdentityState.Exact, [], true, [], []);
        var id = await Publish("finalize-release", Sample(0, 0) with { Readings = [reading] });
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Proposals SET DraftName='working', DraftJson='{}' WHERE ProposalId=$id;";
            command.Parameters.AddWithValue("$id", _proposal.Value);
            command.ExecuteNonQuery();
        }
        var proposals = new ProposalRepository(_database);
        var json = $$"""{"proposalId":"{{_proposal.Value}}"}""";
        var refused = proposals.Finalize("working", "sha256:new", json, "label",
            null, new FinalizeMove(["applied"], "rejected", "Not wanted."));
        Assert.Equal(DraftFinalizationResult.MoveRefused, refused);
        Assert.Equal(1L, ScalarCount("SELECT COUNT(*) FROM AssessmentWordPayloads;"));
        Assert.Single(_repository.ReadPage(Request(id)).Items);

        var moved = proposals.Finalize("working", "sha256:new", json, "label",
            null, new FinalizeMove(["proposed"], "rejected", "Not wanted."));
        Assert.Equal(DraftFinalizationResult.Amended, moved);
        Assert.Equal(0L, ScalarCount("SELECT COUNT(*) FROM AssessmentWordPayloads;"));
        Assert.Throws<ReviewDetailUnavailableException>(() => _repository.ReadPage(Request(id)));
    }

    [Fact]
    public async Task LimitMayChangeWithoutDuplicateOrMissingRows()
    {
        var id = await Publish("limits", Enumerable.Range(0, 17).Select(i => Sample(i, 0)).ToArray());
        var first = _repository.ReadPage(Request(id) with { Limit = 5 });
        var second = _repository.ReadPage(Request(id) with { Limit = 12, Cursor = first.NextCursor });
        Assert.Equal(17, first.Items.Concat(second.Items).Cast<WordRow>().Select(row => row.CaseKey).Distinct().Count());
    }

    [Fact]
    public async Task PurgedDetailDoesNotRestartAtFirstPage()
    {
        var id = await Publish("purge", Sample(0, 0), Sample(1, 0));
        var cursor = _repository.ReadPage(Request(id) with { Limit = 1 }).NextCursor;
        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            ReviewReportRetention.DropDetail(connection, transaction, _proposal.Value, "2026-01-01T00:00:00Z");
            transaction.Commit();
        }
        Assert.Throws<ReviewDetailUnavailableException>(() => _repository.ReadPage(Request(id) with { Cursor = cursor }));
    }

    [Fact]
    public async Task PackedReadingsWriteOneCompressedFilePerReportRoundTripAllCasesAndDeleteCleanly()
    {
        var signature = new ReadingSignature([new ReadingMorpheme(ReadingSignatureFixture.StemEntryId, null, [],
            ReadingSenseStatus.Unresolved, ReadingSignatureFixture.StemMsaId, ReadingSignatureFixture.Id(5), null, true, null, [])]);
        var cases = Enumerable.Range(0, 300).Select(i =>
        {
            var readingBefore = new ReadingRow(signature.Id, Side.Before, IdentityState.Exact,
                [new Morph("stem" + i, "msa", [], "gloss" + i, "")], true, ["e-" + i], ["src-" + i]) { Signature = signature };
            var readingAfter = new ReadingRow(signature.Id, Side.After, IdentityState.Exact,
                [new Morph("stem" + i, "msa", [], "gloss" + i, "")], i % 4 != 0, [], []) { Signature = signature };
            var assertion = new ReviewAssertion("e-" + i, signature.Id, null, ReferenceAuthority.Human,
                "actor", "rev", true, false, i % 3 == 0, ["src-" + i]);
            var source = new SourceRow("src-" + i, "citation-" + i, "line-" + i, null, false, "actor");
            return Sample(i, 1) with
            {
                Changed = i % 2 == 0,
                NewNoParse = i % 5 == 0,
                Flags = i % 5 == 0 ? [ReviewFlagId.NewWordFailures] : [],
                Before = new ReviewCaseSideFacts(Completion.Complete, true, [], ["e-" + i], [], []),
                After = new ReviewCaseSideFacts(i % 7 == 0 ? Completion.Stopped : Completion.Complete, i % 5 != 0,
                    i % 7 == 0 ? ["time-limit"] : [], [], ["e-" + i], []),
                Readings = [readingBefore, readingAfter],
                Assertions = [assertion],
                Sources = [source],
            };
        }).ToArray();
        var effect = new EffectRow("op-1", "effect summary", new ReadTarget(TargetKind.Resource, "detail", "motif://detail", null, null));
        var publication = Publication("packed") with
        {
            AvailableSections = ["effects", "evidence"],
            SectionItems = SectionRows(new ReviewSectionItem("effects", effect))
        };

        var id = await _repository.PublishAsync(publication, Cases(cases), CancellationToken.None);

        var readingsRoot = Path.Combine(_root, "project.motif.db.review-readings");
        Assert.False(Directory.Exists(readingsRoot));
        var payloadBytes = ScalarCount("SELECT COALESCE(SUM(LENGTH(Payload)), 0) FROM AssessmentWordPayloads;");
        Assert.True(payloadBytes > 0);

        foreach (var index in new[] { 0, 7, 15, 299 })
        {
            var word = _repository.ReadWord("project", id, "case-" + index.ToString("D4"), 10);
            var readings = word.Readings.Items.Cast<ReadingRow>().ToArray();
            Assert.Equal(2, readings.Length);
            Assert.Equal("stem" + index, readings[0].Morphs[0].FormId);
            Assert.NotNull(readings[0].Signature);
            var expectations = Assert.IsType<ExpectationRow>(Assert.Single(word.Expectations.Items));
            Assert.Equal("e-" + index, expectations.Id);
            var sources = Assert.IsType<SourceRow>(Assert.Single(word.SourceReferences.Items));
            Assert.Equal("citation-" + index, sources.Citation);
        }
        var allRawEstimate = cases.Sum(c => c.Readings!.Sum(r =>
            JsonSerializer.SerializeToUtf8Bytes<ReviewRow>(r, ReviewJson.Options).Length));
        Assert.True(payloadBytes < allRawEstimate, "Expected compressed SQLite payloads to be smaller than raw reading JSON.");
        Assert.Equal("op-1", Assert.IsType<EffectRow>(Assert.Single(_repository.ReadPage(Request(id) with { Section = "effects" }).Items)).OperationId);

        new ProposalRepository(_database).SetStatus(_proposal, "deferred", null);
        Assert.Equal(0L, ScalarCount("SELECT COUNT(*) FROM AssessmentWordPayloads;"));
    }

    private long ScalarCount(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private Task<ReviewReportId> Publish(string digest, params ReviewCaseDelta[] cases) =>
        _repository.PublishAsync(Publication(digest), Cases(cases), CancellationToken.None);
    private ReviewPageRequest Request(ReviewReportId id) => new("project", id, "wordforms");
    private static ReviewCaseDelta Sample(int i, int count) => Case("case-" + i.ToString("D4")) with
    {
        Memberships = Enumerable.Range(0, count).Select(n => new ReviewMembership("set", "member-" + n, "sampled-tokens", 1, null, null, [])
            { OccurrenceId = "occurrence-" + n, SourceLocator = "place-" + n }).ToArray()
    };

    private ReviewReportPublication Publication(string digest) =>
        new("project", _proposal.Value, "trial", "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(digest))),
            Report(), [], 1_000_000);

    private NewAssessmentRecord Assessment(string id) => new(
        AssessmentId: id, ProposalId: _proposal, ProposalIntentDigest: "sha256:intent", Assessor: "pangloss",
        Kind: "Correctness", ScopeJson: "{}", ScopeDigest: "sha256:scope",
        Subject: new AssessmentSubject.Words(Selection.Create("selection", ["sample"]), "whitespace", "1"),
        BaselineToken: "{}", OutcomeDigest: "sha256:outcome", SemanticDigest: "sha256:semantic",
        GrammarSourceSha256: "sha256:grammar", ModelFingerprint: "fingerprint", Pipeline: "pipeline",
        DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words([]), SavedUtc: null);

    private static ReviewCaseDelta Case(string key) => new(key, key, key, "ws", false, false, false, [], [], [], []);
    private static async IAsyncEnumerable<ReviewCaseDelta> Cases(params ReviewCaseDelta[] cases)
    {
        foreach (var item in cases) { yield return item; await Task.Yield(); }
    }
    private static async IAsyncEnumerable<ReviewCaseDelta> Interrupted()
    {
        yield return Case("a");
        await Task.Yield();
        throw new InvalidOperationException("interrupted");
    }

    private ReportView Report()
    {
        var report = (ReportView)Create(typeof(ReportView));
        return report with
        {
            Schema = "motif.proposal-review-report", SchemaVersion = 1,
            Pins = report.Pins with { ProjectKey = "project", ProposalId = _proposal.Value, TrialJobId = "trial" },
            Summary = report.Summary with
            {
                Notice = "No red flags means only 'not bad', never 'good'.",
                Incomplete = report.Summary.Incomplete with { Label = "Incomplete" },
            },
            FlagEvidence = Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id, EvidenceState.Unavailable, [], 0)).ToArray(),
        };
    }
    private static object Create(Type type)
    {
        if (type == typeof(BaselineToken)) return new BaselineToken("project", "sha256:" + new string('a', 64), "v1",
            "2026-01-01T00:00:00Z", "sha256:" + new string('b', 64));
        if (type == typeof(string)) return "test";
        if (type == typeof(long)) return 1L;
        if (type == typeof(int)) return 1;
        if (type == typeof(double)) return 1d;
        if (type == typeof(bool)) return false;
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0)!;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        if (type == typeof(ReadTarget)) return new ReadTarget(TargetKind.Resource, "test", "motif://test", null, null);
        if (type == typeof(EvidencePin)) return Create(typeof(SetEvidencePin));
        if (type == typeof(FlagFacts) || type == typeof(ParserWorkChange)) return new ParserWorkChange();
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters().Select(parameter =>
            Nullable.GetUnderlyingType(parameter.ParameterType) is not null ||
            new NullabilityInfoContext().Create(parameter).ReadState == NullabilityState.Nullable
                ? null : Create(parameter.ParameterType)).ToArray());
    }
    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
