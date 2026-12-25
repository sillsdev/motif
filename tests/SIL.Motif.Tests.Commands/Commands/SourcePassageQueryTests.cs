using System.Diagnostics;
using System.Security.Cryptography;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.QueryScale;
using Xunit.Abstractions;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

public sealed class SourcePassageQueryTests(ITestOutputHelper output) : IDisposable
{
    private IDisposable? _environment;
    private readonly string _root = MachineScope.UniqueScratch("motif-passage-query-");

    [Fact]
    public void ReadOfAnAbsentStoreDoesNotCreateAnything()
    {
        var project = Project();
        var before = Directory.GetFiles(_root);
        Assert.Equal(RefusalCodes.SourceIndexMissing, Query(project).Refusal?.Code);
        Assert.Equal(before, Directory.GetFiles(_root));
    }

    [Fact]
    public void PagesAreBoundedAndCursorsCannotCrossScopeProjectOrGeneration()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 501);
        var before = SHA256.HashData(File.ReadAllBytes(project.FullFwDataPath));
        var counts = new List<int>();
        SourceIndexRepository.RowsRead.Value = counts.Add;
        ProgressSourceIdentity.BeforeHash.Value = () => throw new InvalidOperationException("Read hashed project content.");
        try
        {
            var first = Query(project, 100);
            Assert.True(first.Succeeded, first.Refusal?.Message);
            Assert.Equal(100, first.Value!.Places.Count);
            Assert.Equal("MAT 1:1#1", first.Value.Places[0].Anchor);
            Assert.Equal("available", first.Value.ApprovedState);
            Assert.All(first.Value.Places, row => Assert.Equal("unmeasured", row.State));
            var second = SourcePassageQuery.Query(new(project.FullFwDataPath, "web", "MAT 1", 200, first.Value.NextCursor));
            Assert.True(second.Succeeded, second.Refusal?.Message);
            Assert.Equal(101, second.Value!.Places[0].Ordinal);
            Assert.Equal(300, second.Value.Places[^1].Ordinal);
            var third = SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 1", 200, second.Value.NextCursor));
            var last = SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 1", 200, third.Value!.NextCursor));
            Assert.Single(last.Value!.Places);
            Assert.Null(last.Value.NextCursor);
            Assert.Equal([101, 201, 201, 1], counts);
            Assert.Equal(RefusalCodes.PagingInvalid,
                SourcePassageQuery.Query(new(project.FullFwDataPath, "other", "MAT 1", Cursor: first.Value.NextCursor)).Refusal?.Code);
            Assert.Equal(RefusalCodes.PagingInvalid,
                SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 2", Cursor: first.Value.NextCursor)).Refusal?.Code);
            ProgressSourceIdentity.BeforeHash.Value = null;
            var other = Project("other");
            using var otherDb = Open(other);
            Publish(otherDb, 501);
            Assert.Equal(RefusalCodes.PagingInvalid,
                SourcePassageQuery.Query(new(other.FullFwDataPath, "WEB", "MAT 1", Cursor: first.Value.NextCursor)).Refusal?.Code);
            Publish(database, 501);
            Assert.Equal(RefusalCodes.SourceGenerationChanged,
                SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 1", Cursor: first.Value.NextCursor)).Refusal?.Code);
        }
        finally { SourceIndexRepository.RowsRead.Value = null; ProgressSourceIdentity.BeforeHash.Value = null; }
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(project.FullFwDataPath)));
    }

    [Fact]
    public void PassagePlacesWithNoLimitFitTheBudgetNameTheTotalAndPageToEveryPlace()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 501);
        var ordinals = new List<int>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 1", Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page.Value!) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes,
                "a Passage page with no limit must fit 8 KB");
            Assert.Equal(501, page.Value!.Total);
            ordinals.AddRange(page.Value.Places.Select(place => place.Ordinal));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "501 places must not fit one 8 KB page");
        Assert.Equal(Enumerable.Range(1, 501), ordinals);
        Assert.Equal(13, Query(project, 13).Value!.Places.Count);
    }

    [Fact]
    public void SourceProgressPassagesWithNoLimitFitTheBudgetNameTheTotalAndPageToEveryPassage()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 1);
        using (var connection = database.OpenConnection())
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "WITH RECURSIVE n(i) AS (SELECT 2 UNION ALL SELECT i+1 FROM n WHERE i<400) " +
                "INSERT INTO SourcePassages SELECT 'WEB','PASSAGE ' || printf('%04d', i),'PASSAGE ' || printf('%04d', i) || ' of the long locator','hash',7,5 FROM n;";
            insert.ExecuteNonQuery();
        }
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = SourceProgressQuery.Query(project.FullFwDataPath, "WEB", "passages", null, cursor);
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page.Value!) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes,
                "a Source progress page with no limit must fit 8 KB");
            Assert.Equal(400, page.Value!.Total);
            seen.AddRange(page.Value.Passages.Select(passage => passage.Id));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "400 Passages must not fit one 8 KB page");
        Assert.Equal(400, seen.Distinct().Count());
        Assert.Equal(4, SourceProgressQuery.Query(project.FullFwDataPath, "WEB", "passages", 4).Value!.Passages.Count);
    }

    [Fact]
    public void SourceProgressReadsDenominatorsWithoutReadingPlacesAndRefusesStaleGenerations()
    {
        var project = Project();
        Assert.Equal(RefusalCodes.SourceIndexMissing, SourceProgressQuery.Query(project.FullFwDataPath, "WEB").Refusal?.Code);
        using var database = Open(project);
        Publish(database, 501);
        using (var connection = database.OpenConnection())
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO SourcePassages VALUES ('WEB','MAT 2','MAT 2','hash',7,5);";
            insert.ExecuteNonQuery();
        }
        var work = new List<(int Statements, int Rows)>();
        SourceProgressQuery.ReadWork.Value = (statements, rows) => work.Add((statements, rows));
        SourceIndexRepository.RowsRead.Value = _ => throw new InvalidOperationException("Read word places.");
        ProgressSourceIdentity.BeforeHash.Value = () => throw new InvalidOperationException("Read hashed project content.");
        try
        {
            var summary = SourceProgressQuery.Query(project.FullFwDataPath, "web");
            Assert.True(summary.Succeeded, summary.Refusal?.Message);
            Assert.Equal(506, summary.Value!.EligiblePlaces);
            Assert.Equal(0, summary.Value.ApprovedPlaces);
            Assert.Equal("available", summary.Value.ApprovedState);
            var page = SourceProgressQuery.Query(project.FullFwDataPath, "WEB", "passages", 1);
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.Equal(501, Assert.Single(page.Value!.Passages).EligiblePlaces);
            Assert.Equal(0, page.Value.Passages[0].ApprovedPlaces);
            Assert.Equal(summary.Value.EvidenceRevision, page.Value.EvidenceRevision);
            Assert.NotNull(page.Value.NextCursor);
            var next = SourceProgressQuery.Query(project.FullFwDataPath, "WEB", "passages", 1, page.Value.NextCursor);
            Assert.True(next.Succeeded, next.Refusal?.Message);
            Assert.Equal(5, Assert.Single(next.Value!.Passages).EligiblePlaces);
            Assert.Null(next.Value.NextCursor);
            Assert.Equal([(1, 0), (2, 2), (2, 1)], work);
            Assert.Equal(RefusalCodes.PagingInvalid,
                SourceProgressQuery.Query(project.FullFwDataPath, "OTHER", "passages", 1, page.Value.NextCursor).Refusal?.Code);
            new SourceIndexRepository(database).MarkPending("WEB");
            Assert.Equal(RefusalCodes.SourceIndexStale, SourceProgressQuery.Query(project.FullFwDataPath, "WEB").Refusal?.Code);
            Assert.Equal(RefusalCodes.SourceGenerationChanged,
                SourceProgressQuery.Query(project.FullFwDataPath, "WEB", "passages", 1, page.Value.NextCursor).Refusal?.Code);
        }
        finally
        {
            SourceProgressQuery.ReadWork.Value = null;
            SourceIndexRepository.RowsRead.Value = null;
            ProgressSourceIdentity.BeforeHash.Value = null;
        }
    }

    [Fact]
    public void UnicodeSourceIdsUseTheSameCaseInsensitiveIdentityAsTheSourceList()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 1, sourceId: "ñandú");
        var result = SourcePassageQuery.Query(new(project.FullFwDataPath, "ÑANDÚ", "MAT 1"));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Single(result.Value!.Places);
    }

    [Fact]
    public void MissingRemovedUnsupportedAndUnknownPassagesAreExplicit()
    {
        var project = Project();
        using var database = Open(project);
        Assert.Equal(RefusalCodes.SourceIndexMissing, Query(project).Refusal?.Code);
        Publish(database, 1);
        Assert.Equal(RefusalCodes.SourceNotFound,
            SourcePassageQuery.Query(new(project.FullFwDataPath, "NOPE", "MAT 1")).Refusal?.Code);
        Assert.Equal(RefusalCodes.SourceChapterNotInSource,
            SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 99")).Refusal?.Code);
        Publish(database, 1, status: "Removed");
        Assert.Equal(RefusalCodes.SourceIdRemoved, Query(project).Refusal?.Code);
        Publish(database, 1, kind: "Corpus");
        Assert.Equal(RefusalCodes.SourceKindUnsupported, Query(project).Refusal?.Code);
        Publish(database, 1);
        File.Delete(Path.Combine(Folder(project), "Settings.xml"));
        Assert.Equal(RefusalCodes.SourceFolderMissing, Query(project).Refusal?.Code);
    }

    [Fact]
    public void PendingSourceProjectWritingSystemAndPolicyChangesRefuseWithoutRebuilding()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 1);
        new SourceIndexRepository(database).MarkPending("WEB");
        Assert.Equal(RefusalCodes.SourceIndexStale, Query(project).Refusal?.Code);
        Publish(database, 1);
        File.AppendAllText(Path.Combine(Folder(project), "book"), "changed");
        Assert.Equal(RefusalCodes.SourceIndexStale, Query(project).Refusal?.Code);
        Publish(database, 1);
        File.AppendAllText(project.FullFwDataPath, "changed");
        Assert.Equal(RefusalCodes.SourceIndexStale, Query(project).Refusal?.Code);
        Publish(database, 1);
        var ws = Path.Combine(Path.GetDirectoryName(project.FullFwDataPath)!, "WritingSystemStore");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "test.ldml"), "changed");
        Assert.Equal(RefusalCodes.SourceIndexStale, Query(project).Refusal?.Code);
        Publish(database, 1, tokenizer: "unknown-policy");
        Assert.Equal(RefusalCodes.SourceIndexStale, Query(project).Refusal?.Code);
    }

    [Fact]
    public void AForegroundDeferredSourceIndexRefusesNamingTheCaptureThatRecoversIt()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 1);
        using (var connection = database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            SourceIndexRepository.MarkAllDeferred(connection, transaction);
            transaction.Commit();
        }

        var refused = Query(project).Refusal;

        Assert.Equal(RefusalCodes.SourceIndexStale, refused?.Code);
        Assert.Contains("foreground-only", refused!.Message, StringComparison.Ordinal);
        Assert.Contains("without --no-background", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("running worker rebuilds", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FieldWorksTextsPagesAndTotalsUseTheSameQueriesWithoutAFolderOrKindBranching()
    {
        var project = Project();
        using var database = Open(project);
        var textId = Guid.NewGuid().ToString("D");
        PublishTexts(database, textId, 450);
        var counts = new List<int>();
        SourceIndexRepository.RowsRead.Value = counts.Add;
        ProgressSourceIdentity.BeforeHash.Value = () => throw new InvalidOperationException("Read hashed project content.");
        try
        {
            var first = SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId.ToLowerInvariant(),
                textId.ToUpperInvariant(), 200));
            Assert.True(first.Succeeded, first.Refusal?.Message);
            Assert.Equal(200, first.Value!.Places.Count);
            Assert.Equal("seg#0", first.Value.Places[0].Anchor);
            Assert.Equal("fw:word", first.Value.Places[0].WordformKey);
            Assert.Equal("fw-word-id", first.Value.Places[0].FieldWorksWordformId);
            Assert.Equal("unavailable", first.Value.ApprovedState);
            Assert.Equal(textId, first.Value.Ref);
            var second = SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, textId, 200,
                first.Value.NextCursor));
            Assert.Equal(201, second.Value!.Places[0].Ordinal);
            var last = SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, textId, 200,
                second.Value.NextCursor));
            Assert.Equal(50, last.Value!.Places.Count);
            Assert.Null(last.Value.NextCursor);
            Assert.Equal([201, 201, 50], counts);
            var work = new List<(int Statements, int Rows)>();
            SourceProgressQuery.ReadWork.Value = (statements, rows) => work.Add((statements, rows));
            SourceIndexRepository.RowsRead.Value = _ => throw new InvalidOperationException("Read word places.");
            var total = SourceProgressQuery.Query(project.FullFwDataPath, FieldWorksTextsIndex.SourceId);
            Assert.True(total.Succeeded, total.Refusal?.Message);
            Assert.Equal(440, total.Value!.EligiblePlaces);
            Assert.Equal("unavailable", total.Value.ApprovedState);
            Assert.Null(total.Value.ApprovedPlaces);
            Assert.Equal([(1, 0)], work);
            Assert.Equal(RefusalCodes.SourceRefInvalid,
                SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, "MAT 1")).Refusal?.Code);
            Assert.Equal(RefusalCodes.SourceChapterNotInSource,
                SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, Guid.NewGuid().ToString())).Refusal?.Code);
        }
        finally
        {
            SourceIndexRepository.RowsRead.Value = null;
            SourceProgressQuery.ReadWork.Value = null;
            ProgressSourceIdentity.BeforeHash.Value = null;
        }
    }

    [Fact]
    public void FieldWorksTextsWithoutARowYetAreMissingEvenWhenOtherSourcesAreIndexed()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 1);
        Assert.Equal(RefusalCodes.SourceIndexMissing, SourcePassageQuery.Query(
            new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, Guid.NewGuid().ToString())).Refusal?.Code);
        Assert.Equal(RefusalCodes.SourceNotFound,
            SourcePassageQuery.Query(new(project.FullFwDataPath, "NOPE", "MAT 1")).Refusal?.Code);
    }

    [Fact]
    public void FieldWorksTextsAreExplicitlyMissingOrStaleAndAParatextSourceRefusesATextId()
    {
        var project = Project();
        using var database = Open(project);
        var textId = Guid.NewGuid().ToString("D");
        Assert.Equal(RefusalCodes.SourceIndexMissing,
            SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, textId)).Refusal?.Code);
        PublishTexts(database, textId, 3);
        Publish(database, 1);
        Assert.Equal(RefusalCodes.SourceRefInvalid,
            SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", textId)).Refusal?.Code);
        new SourceIndexRepository(database).MarkPending(FieldWorksTextsIndex.SourceId);
        Assert.Equal(RefusalCodes.SourceIndexStale,
            SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, textId)).Refusal?.Code);
        Assert.Equal(RefusalCodes.SourceIndexStale, SourceProgressQuery.Query(project.FullFwDataPath, FieldWorksTextsIndex.SourceId).Refusal?.Code);
        PublishTexts(database, textId, 3);
        File.AppendAllText(project.FullFwDataPath, "changed");
        Assert.Equal(RefusalCodes.SourceIndexStale,
            SourcePassageQuery.Query(new(project.FullFwDataPath, FieldWorksTextsIndex.SourceId, textId)).Refusal?.Code);
        Assert.Equal(RefusalCodes.SourceIndexStale, SourceProgressQuery.Query(project.FullFwDataPath, FieldWorksTextsIndex.SourceId).Refusal?.Code);
    }

    [Fact]
    public void SourceProgressQueryBoundsHundredsOfStoredWarningsWithinTheReadBudget()
    {
        var project = Project();
        using var database = Open(project);
        var textId = Guid.NewGuid().ToString("D");
        var warnings = Enumerable.Range(0, 120)
            .Select(i => $"Text 'Sample {i}' ({textId}), word 'sample{i}': dangling MorphRA reference (missing-{i:D4}).")
            .ToArray();
        var identity = new SourceIndexIdentity("", "", "", "Active", "qaa",
            ProgressSourceIdentity.Capture(project.FullFwDataPath)!.Serialize(), []) { Warnings = warnings };
        var repository = new SourceIndexRepository(database);
        var state = new SourceIndexState(FieldWorksTextsIndex.SourceId, FieldWorksTextsIndex.Kind,
            Guid.NewGuid().ToString("N"), "digest", identity.Serialize(), "ready",
            FieldWorksTextsIndex.TokenizerVersion, FieldWorksTextsIndex.AnchorVersion);
        using (var stage = SourceIndexStage.Begin(state))
        {
            stage.AddPassage(new(textId, textId, "h", 0, 0));
            using var completed = stage.Complete("digest");
            Assert.True(repository.Publish(completed, ""));
        }

        var response = SourceProgressQuery.Query(project.FullFwDataPath, FieldWorksTextsIndex.SourceId);

        Assert.True(response.Succeeded, response.Refusal?.Message);
        Assert.True(response.Value!.Warnings.Count < warnings.Length);
        Assert.Contains("omitted", response.Value.Warnings[^1], StringComparison.Ordinal);
        var jsonBytes = System.Text.Encoding.UTF8.GetByteCount(
            SIL.Motif.Contract.Responses.ProjectionJson.Serialize(response.Value));
        Assert.True(jsonBytes < SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes,
            $"Expected serialized progress response under 8 KB budget, got {jsonBytes} bytes.");
    }

    [Fact]
    public void SourceProgressQueryClipsAnOversizedNonAsciiFirstWarningToTheJsonBudget()
    {
        var project = Project();
        using var database = Open(project);
        var textId = Guid.NewGuid().ToString("D");
        var huge = string.Concat(Enumerable.Repeat("அ", 2000));
        var identity = new SourceIndexIdentity("", "", "", "Active", "qaa",
            ProgressSourceIdentity.Capture(project.FullFwDataPath)!.Serialize(), []) { Warnings = [huge, "second"] };
        var repository = new SourceIndexRepository(database);
        var state = new SourceIndexState(FieldWorksTextsIndex.SourceId, FieldWorksTextsIndex.Kind,
            Guid.NewGuid().ToString("N"), "digest", identity.Serialize(), "ready",
            FieldWorksTextsIndex.TokenizerVersion, FieldWorksTextsIndex.AnchorVersion);
        using (var stage = SourceIndexStage.Begin(state))
        {
            stage.AddPassage(new(textId, textId, "h", 0, 0));
            using var completed = stage.Complete("digest");
            Assert.True(repository.Publish(completed, ""));
        }

        var response = SourceProgressQuery.Query(project.FullFwDataPath, FieldWorksTextsIndex.SourceId);

        Assert.True(response.Succeeded, response.Refusal?.Message);
        Assert.Equal(2, response.Value!.Warnings.Count);
        Assert.EndsWith("...", response.Value.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("omitted", response.Value.Warnings[1], StringComparison.Ordinal);
        var warningBytes = SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(response.Value.Warnings);
        Assert.True(warningBytes <= 2048, $"Expected warnings JSON <= 2048 bytes, got {warningBytes}.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    [InlineData(-1)]
    public void InvalidLimitsAreRefusedBeforeStorage(int limit) => Assert.Equal(RefusalCodes.PagingInvalid,
        SourcePassageQuery.Query(new("unused", "WEB", "MAT 1", limit)).Refusal?.Code);

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("e30=")]
    public void InvalidCursorsAreRefusedBeforeStorage(string cursor) => Assert.Equal(RefusalCodes.PagingInvalid,
        SourcePassageQuery.Query(new("unused", "WEB", "MAT 1", Cursor: cursor)).Refusal?.Code);

    [Fact]
    public void CorruptLocalSettingsAreLeftByteForByteInPlace()
    {
        var project = Project();
        using var database = Open(project);
        Publish(database, 1);
        var local = ScriptureLocalStore.ForInstallation().FilePath;
        var old = File.ReadAllText(local);
        try
        {
            File.WriteAllText(local, "invalid-json");
            Assert.Equal(RefusalCodes.SourceFolderMissing, Query(project).Refusal?.Code);
            Assert.Equal("invalid-json", File.ReadAllText(local));
        }
        finally { File.WriteAllText(local, old); }
    }

    [SlowScaleFact]
    [Trait("Category", "SlowScale")]
    public void CebSizedIndexReportsWarmPageAndPendingPublicationCosts()
    {
        var project = Project();
        using var database = Open(project);
        var watch = Stopwatch.StartNew();
        Publish(database, 835650);
        output.WriteLine($"835650-place generation: {watch.Elapsed.TotalSeconds:F2} s");
        _ = Query(project);
        foreach (var limit in new[] { 100, 200 })
        {
            var (result, allocated) = WorkBudget.Measure(() => SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 1", limit)));
            Assert.True(result.Succeeded, result.Refusal?.Message);
            Assert.Equal(limit, result.Value!.Places.Count);
            output.WriteLine($"Warm {limit}-place page: {allocated} bytes");
            // A page costs about its places, not the 835,650 indexed; the bound has no fixed slack.
            Assert.True(allocated <= limit * 10_000L, $"a warm page allocated {allocated:N0} bytes for {limit} places.");
        }
        var enqueueBytes = WorkBudget.Measure(() => SourceIndexRefresh.Enqueue(database));
        output.WriteLine($"Apply-side pending publication and durable enqueue: {enqueueBytes} bytes");
        Assert.True(enqueueBytes <= 100_000, $"the durable enqueue allocated {enqueueBytes:N0} bytes.");
    }

    private ProjectLocator Project(string name = "project")
    {
        Directory.CreateDirectory(_root);
        _environment ??= MotifSettings.Push((MotifSettings.UserDataHome, _root));
        var path = Path.Combine(_root, name + ".fwdata");
        File.WriteAllText(path, "saved-file-placeholder");
        return new(path, name);
    }

    private static MotifDatabase Open(ProjectLocator project) => MotifDatabase.OpenOwned(
        ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
    private static string Folder(ProjectLocator project) => Path.Combine(Path.GetDirectoryName(project.FullFwDataPath)!,
        project.FieldWorksProjectIdentity + "-source");
    private static CommandOutcome<SIL.Motif.Contract.Responses.SourcePassageResponse> Query(ProjectLocator project, int? limit = null) =>
        SourcePassageQuery.Query(new(project.FullFwDataPath, "WEB", "MAT 1", limit));

    private static void Publish(MotifDatabase database, int count, string status = "Active", string kind = "Paratext",
        string? tokenizer = null, string sourceId = "WEB")
    {
        var project = database.Project;
        var folder = Folder(project);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Settings.xml"), "settings-placeholder");
        File.WriteAllText(Path.Combine(folder, "book"), "source-placeholder");
        ScriptureLocalStore.ForInstallation().SetSourcePath(ProjectWorkspaceKey.Compute(project), sourceId, folder);
        var identity = new SourceIndexIdentity(folder, "MAT", "English", status, "en",
            ProgressSourceIdentity.Capture(project.FullFwDataPath)!.Serialize(), SourceIndexIdentity.Metadata(folder));
        var state = new SourceIndexState(sourceId, kind, Guid.NewGuid().ToString("N"), "digest", identity.Serialize(), "ready",
            tokenizer ?? ParatextPassages.TokenizerVersion, ParatextPassages.AnchorVersion);
        new SourceIndexRepository(database).Publish(state, [new("MAT 1", "MAT 1", "hash", count, count)],
            [new("word", "en", "word", "Word")], Enumerable.Range(1, count)
                .Select(i => new SourceWordPlace("MAT 1", i, "MAT 1:1#" + i, "MAT 1:1", "Word", "word")));
    }

    private static void PublishTexts(MotifDatabase database, string textId, int count)
    {
        var identity = new SourceIndexIdentity("", "", "", "Active", "en",
            ProgressSourceIdentity.Capture(database.Project.FullFwDataPath)!.Serialize(), []);
        var state = new SourceIndexState(FieldWorksTextsIndex.SourceId, FieldWorksTextsIndex.Kind, Guid.NewGuid().ToString("N"),
            "digest", identity.Serialize(), "ready", FieldWorksTextsIndex.TokenizerVersion, FieldWorksTextsIndex.AnchorVersion);
        new SourceIndexRepository(database).Publish(state, [new(textId, textId, "hash", count, count - Math.Min(count, 10))],
            [new("fw:word", "en", "word", "Word", "fw-word-id")], Enumerable.Range(1, count)
                .Select(i => new SourceWordPlace(textId, i, "seg#" + (i - 1), "1", "Word", "fw:word")));
    }

    public void Dispose()
    {
        _environment?.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
