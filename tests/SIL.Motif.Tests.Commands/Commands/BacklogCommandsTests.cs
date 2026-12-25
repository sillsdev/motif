using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The Backlog (ADR 0047): what may be recorded, how state is read off linked Proposals, and what survives an export.</summary>
public sealed class BacklogCommandsTests(BacklogCommandsTests.SharedBacklogFixture shared)
    : IClassFixture<BacklogCommandsTests.SharedBacklogFixture>, IDisposable
{
    public sealed class SharedBacklogFixture : IDisposable
    {
        private readonly TestTempDirectory _snapshotRoot = TestTempDirectory.Create("motif-backlog-snap-");
        private readonly TestTempDirectory _workRoot = TestTempDirectory.Create("motif-backlog-work-");
        private readonly Dictionary<string, string> _emptySnapshots = new(StringComparer.Ordinal);

        public string ValidExportPath { get; }

        public SharedBacklogFixture()
        {
            try
            {
                foreach (var name in new[] { "backlog", "target" })
                    _emptySnapshots[name] = BuildEmptySnapshot(name);

                var exportSource = RestoreEmpty("export-source");
                Assert.True(BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(exportSource, V, "area:noun", "Nouns")).Succeeded);
                Add(exportSource, "parent", labels: ["area:noun"]);
                Add(exportSource, "child", parent: "BI-1", blockedBy: ["BI-1"]);
                Add(exportSource, "dropped");
                Assert.True(Close(exportSource, "BI-3", drop: "no", supersededBy: "BI-1").Succeeded);
                ValidExportPath = Path.Combine(_snapshotRoot.FullName, "valid.jsonl");
                Assert.True(BacklogCommands.Export(new ExportBacklogRequest(exportSource, V, ValidExportPath), TestActors.Person).Succeeded);
                ResetDirectory(Path.GetDirectoryName(exportSource)!);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public string RestoreEmpty(string name)
        {
            var destDir = Path.Combine(_workRoot.FullName, name);
            ResetDirectory(destDir);
            var fwDataPath = Path.Combine(destDir, name + ".fwdata");
            if (_emptySnapshots.TryGetValue(name, out var snapshotDir))
            {
                DeleteOrphanSidecarsForSnapshot(snapshotDir, destDir);
                CopyDirectory(snapshotDir, destDir);
            }
            else
            {
                Directory.CreateDirectory(destDir);
                File.WriteAllText(fwDataPath, "placeholder");
            }
            return fwDataPath;
        }

        private string BuildEmptySnapshot(string name)
        {
            var buildDir = Path.Combine(_workRoot.FullName, name);
            var snapshotDir = Path.Combine(_snapshotRoot.FullName, name + "-snapshot");
            ResetDirectory(buildDir);
            Directory.CreateDirectory(buildDir);
            var fwDataPath = Path.Combine(buildDir, name + ".fwdata");
            File.WriteAllText(fwDataPath, "placeholder");
            using (ProjectMotifDatabase.Open(fwDataPath)) { }
            SnapshotDirectoryAtomic(buildDir, snapshotDir);
            ResetDirectory(buildDir);
            return snapshotDir;
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAndCheckpoint(sourceDir);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void ResetDirectory(string path)
        {
            QuiesceAllDatabases(path);
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }

        private static void DeleteOrphanSidecarsForSnapshot(string snapshotDir, string destDir)
        {
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var sourceDb in Directory.EnumerateFiles(snapshotDir, pattern, SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(snapshotDir, sourceDb);
                    StoreFiles.DeleteOrphanSidecars(Path.Combine(destDir, relative));
                }
        }

        private static void QuiesceAndCheckpoint(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var databasePath in Directory.EnumerateFiles(root, "*.motif.db", SearchOption.AllDirectories))
            {
                StoreFiles.Quiesce(databasePath);
                if (!File.Exists(databasePath)) continue;
                MotifDatabase.CheckpointHeldExclusively(databasePath);
            }
        }

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
            {
                string[] paths;
                try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var databasePath in paths)
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (IsSkippedCopyFile(file)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
            }
        }

        private static bool IsSkippedCopyFile(string file) =>
            file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            file.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_workRoot.FullName);
            QuiesceAllDatabases(_snapshotRoot.FullName);
            _workRoot.Dispose();
            _snapshotRoot.Dispose();
        }
    }

    private const string V = "1.0";
    private readonly TestTempDirectory _temp = TestTempDirectory.Create("motif-backlog-files-");
    private string _root => _temp.FullName;

    public void Dispose() => _temp.Dispose();

    private string NewProject(string name = "backlog") => shared.RestoreEmpty(name);

    private static BacklogItemView Add(string project, string title, string? parent = null, bool question = false,
        IReadOnlyList<string>? labels = null, IReadOnlyList<string>? blockedBy = null, Actor? actor = null)
    {
        var outcome = BacklogCommands.Add(new AddBacklogItemRequest(project, V, title, Parent: parent, Question: question,
            Labels: labels, BlockedBy: blockedBy), actor ?? TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Item;
    }

    private static BacklogItemView Show(string project, string id)
    {
        var outcome = BacklogCommands.Show(new ShowBacklogItemRequest(project, V, id));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!.Item;
    }

    private static string? Code<T>(CommandOutcome<T> outcome) where T : class
    {
        Assert.False(outcome.Succeeded);
        return outcome.Refusal?.Code;
    }

    private static CommandOutcome<BacklogItemResponse> Close(string project, string id, bool done = false, string? answer = null,
        string? drop = null, string? supersededBy = null, string? mergedInto = null, bool cascade = false, string? guide = null) =>
        BacklogCommands.Close(new CloseBacklogItemRequest(project, V, id, done, answer, guide, drop, supersededBy, mergedInto, cascade), TestActors.Person);

    private static CommandOutcome<BacklogItemResponse> Link(string project, string id, string? blockedBy = null, string? foundDuring = null,
        string? followUpOf = null, string? resolvedBy = null, string? guide = null, string? needsDecision = null, string? ask = null) =>
        BacklogCommands.Link(new LinkBacklogItemRequest(project, V, id, blockedBy, foundDuring, followUpOf, resolvedBy, guide, needsDecision, ask), TestActors.Person);

    // A Proposal for an item to be resolved by, in the given stored status ("draft" is a Draft).
    private static string Proposal(string project, string name, string status)
    {
        var id = CanonicalId.Mint();
        using var database = ProjectMotifDatabase.Open(project);
        var repository = new ProposalRepository(database);
        repository.CreateDraft(name, id, $$"""{"proposalId":"{{id.Value}}","contractVersions":{},"requires":[],"operations":[]}""",
            TestActors.Person.Identity);
        if (status != "draft") repository.SetStatus(id, status, null);
        return id.Value;
    }

    [Fact]
    public void TheRungsTriedAreWrittenByAddReplacedByEditAndKeptWhenEditLeavesThemOut()
    {
        var project = NewProject();
        var added = BacklogCommands.Add(new AddBacklogItemRequest(project, V, "Plural -ti", RungTried: [1, 2]), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        Assert.Equal([1, 2], Show(project, "BI-1").RungTried);

        Assert.True(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-1", Title: "x"), TestActors.Person).Succeeded);
        Assert.Equal([1, 2], Show(project, "BI-1").RungTried);

        Assert.True(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-1", RungTried: [3]), TestActors.Person).Succeeded);
        Assert.Equal([3], Show(project, "BI-1").RungTried);

        Assert.False(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-1", RungTried: [0]), TestActors.Person).Succeeded);
    }

    [Fact]
    public void AnAddedItemGetsTheNextPermanentIdAndIsOpen()
    {
        var project = NewProject();
        var first = Add(project, "Plural -ti");
        var second = Add(project, "Plural -ni");

        Assert.Equal("BI-1", first.Id);
        Assert.Equal("BI-2", second.Id);
        Assert.Equal(("open", null, null), (first.Status, first.Stage, first.Outcome));
        Assert.Equal(2, BacklogCommands.List(new ListBacklogRequest(project, V)).Value!.Total);
    }

    [Fact]
    public void IdsAreNeverReusedAfterAnItemIsClosedOrDropped()
    {
        var project = NewProject();
        Add(project, "one");
        Add(project, "two");
        Assert.True(Close(project, "BI-2", drop: "not wanted").Succeeded);
        Assert.True(Close(project, "BI-1", done: true).Succeeded);

        Assert.Equal("BI-3", Add(project, "three").Id);
    }

    [Fact]
    public void IdsAreKeptWhenAnExportIsImportedIntoAnotherStoreAndNeverReusedThere()
    {
        var source = NewProject("source");
        Add(source, "one");
        Add(source, "two");
        Close(source, "BI-2", drop: "not wanted");
        var file = Path.Combine(_root, "backlog.jsonl");
        Assert.True(BacklogCommands.Export(new ExportBacklogRequest(source, V, file), TestActors.Person).Succeeded);

        var target = NewProject("target");
        var imported = BacklogCommands.Import(new ImportBacklogRequest(target, V, file));

        Assert.True(imported.Succeeded, imported.Refusal?.Message);
        Assert.Equal(2, imported.Value!.Imported);
        Assert.Equal("dropped", Show(target, "BI-2").Outcome);
        Assert.Equal("BI-3", Add(target, "three").Id);
    }

    [Fact]
    public void AnExportOverTheReadBudgetIsRefusedOnStdoutWithTheFlagThatWritesItAndFitsInAFile()
    {
        var project = NewProject();
        Add(project, "one");
        var small = BacklogCommands.Export(new ExportBacklogRequest(project, V), TestActors.Person);
        Assert.True(small.Succeeded, small.Refusal?.Message);
        Assert.Equal(1, small.Value!.Items);

        var seed = new StringBuilder();
        seed.Append(JsonSerializer.Serialize(new { kind = "header", schema = 1 })).Append('\n');
        for (var item = 0; item < 40; item++)
        {
            var seq = item + 2;
            seed.Append(JsonSerializer.Serialize(new
            {
                kind = "item",
                id = $"BI-{seq}",
                title = "item " + item + " " + new string('x', 300),
                position = seq,
            })).Append('\n');
        }
        var seedFile = Path.Combine(_root, "budget-seed.jsonl");
        File.WriteAllText(seedFile, seed.ToString());
        Assert.True(BacklogCommands.Import(new ImportBacklogRequest(project, V, seedFile)).Succeeded);
        var refused = BacklogCommands.Export(new ExportBacklogRequest(project, V), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal("backlog.export-over-budget", refused.Refusal!.Code);
        Assert.Contains("--out", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.True(int.Parse(refused.Refusal.Facts!["bytes"], System.Globalization.CultureInfo.InvariantCulture) >
            int.Parse(refused.Refusal.Facts["budgetBytes"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("41 item(s)", refused.Refusal.Message, StringComparison.Ordinal);

        var file = Path.Combine(_root, "big.jsonl");
        var written = BacklogCommands.Export(new ExportBacklogRequest(project, V, file), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(41, written.Value!.Items);
        Assert.True(new FileInfo(file).Length > SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
        Assert.False(BacklogCommands.Export(new ExportBacklogRequest(project, V, file), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ExportThenImportIsIdempotentAndAChangedItemIsRefused()
    {
        var project = NewProject();
        Assert.True(BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(project, V, "area:noun", "Nouns")).Succeeded);
        Add(project, "parent", labels: ["area:noun"]);
        Add(project, "child", parent: "BI-1", blockedBy: ["pangloss#891"]);
        Link(project, "BI-2", needsDecision: "owner", ask: "Keep it?");
        Close(project, "BI-2", answer: "Not now.");
        Close(project, "BI-1", done: true);
        var file = Path.Combine(_root, "backlog.jsonl");
        var export = BacklogCommands.Export(new ExportBacklogRequest(project, V, file), TestActors.Person);
        Assert.Equal((1, 2), (export.Value!.Labels, export.Value.Items));
        var first = File.ReadAllText(file);

        var again = BacklogCommands.Import(new ImportBacklogRequest(project, V, file));
        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal((0, 2), (again.Value!.Imported, again.Value.Unchanged));
        Assert.True(BacklogCommands.Export(new ExportBacklogRequest(project, V, file, Force: true), TestActors.Person).Succeeded);
        Assert.Equal(first, File.ReadAllText(file));

        var other = NewProject("other");
        Assert.True(BacklogCommands.Import(new ImportBacklogRequest(other, V, file)).Succeeded);
        Assert.True(BacklogCommands.Export(new ExportBacklogRequest(other, V, Path.Combine(_root, "other.jsonl")), TestActors.Person).Succeeded);
        Assert.Equal(first.Split('\n')[1..], File.ReadAllText(Path.Combine(_root, "other.jsonl")).Split('\n')[1..]);
        var show = Show(other, "BI-2");
        Assert.Equal("BI-1", show.Parent);
        Assert.Contains(show.Links, link => link.Kind == "needs-decision" && link.Ref == "owner" && link.Text == "Keep it?" && !link.Cleared);

        var changed = File.ReadAllText(file).Replace("\"title\":\"child\"", "\"title\":\"renamed\"");
        File.WriteAllText(file, changed);
        Assert.Equal("backlog.id-conflict", Code(BacklogCommands.Import(new ImportBacklogRequest(project, V, file))));
    }

    // An export with a label, a parent, a child blocked by it and a dropped item, to be damaged one way at a time.
    private string ValidExport() => shared.ValidExportPath;

    private string Damaged(string valid, string from, string to)
    {
        var text = File.ReadAllText(valid);
        var at = text.IndexOf(from, StringComparison.Ordinal);
        Assert.True(at >= 0, $"The export has no '{from}'.");
        var file = Path.Combine(_root, "damaged-" + Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(file, text[..at] + to + text[(at + from.Length)..]);
        return file;
    }

    private void AssertNothingWritten(string project)
    {
        Assert.Equal(0, BacklogCommands.List(new ListBacklogRequest(project, V)).Value!.Total);
        Assert.Empty(BacklogCommands.ListLabels(new ListBacklogLabelsRequest(project, V)).Value!.Labels);
    }

    [Theory]
    [InlineData("\"outcome\":\"dropped\"", "\"outcome\":\"finished\"", "closed/outcome")]
    [InlineData("\"parent\":\"BI-1\"", "\"parent\":\"BI-77\"", "parent")]
    [InlineData("\"parent\":\"BI-1\"", "\"parent\":\"first\"", "parent")]
    [InlineData("\"id\":\"BI-3\"", "\"id\":\"BI-99999999999\"", "id")]
    [InlineData("\"id\":\"BI-3\"", "\"id\":\"BI-2\"", "id")]
    [InlineData("\"position\":1", "\"position\":0", "position")]
    [InlineData("\"position\":1", "\"position\":\"one\"", "position")]
    [InlineData("\"position\":1", "\"position\":99999999999", "position")]
    [InlineData("\"tried\":[]", "\"planned\":0,\"tried\":[]", "rung/planned")]
    [InlineData("\"labels\":[\"area:noun\"]", "\"labels\":[\"area:verb\"]", "labels")]
    [InlineData("\"labels\":[\"area:noun\"]", "\"labels\":[\"area noun\"]", "labels")]
    [InlineData("\"ref\":\"BI-1\"", "\"ref\":\"BI-88\"", "links/ref")]
    [InlineData("\"kind\":\"blocked-by\"", "\"kind\":\"bogus\"", "links/kind")]
    [InlineData("\"supersededBy\":\"BI-1\"", "\"supersededBy\":\"BI-55\"", "closed/supersededBy")]
    [InlineData("\"words\":[]", "\"effect\":\"sideways\",\"words\":[]", "effect")]
    public void ImportRefusesAnyBadLineNamingItsLineAndFieldAndWritesNothing(string from, string to, string field)
    {
        var valid = ValidExport();
        var file = Damaged(valid, from, to);
        var target = NewProject("target");

        var outcome = BacklogCommands.Import(new ImportBacklogRequest(target, V, file));

        Assert.Equal("backlog.file-invalid", Code(outcome));
        Assert.Contains($"field '{field}'", outcome.Refusal!.Message);
        Assert.Matches(@"line \d+", outcome.Refusal.Message);
        AssertNothingWritten(target);
    }

    [Fact]
    public void ImportRefusesAParentLoopAndABlockerLoopAndWritesNothing()
    {
        var valid = ValidExport();
        var parentLoop = Damaged(valid, "\"kind\":\"item\",\"id\":\"BI-1\",", "\"kind\":\"item\",\"id\":\"BI-1\",\"parent\":\"BI-2\",");
        var blockerLoop = Damaged(valid, "\"links\":[]", "\"links\":[{\"kind\":\"blocked-by\",\"ref\":\"BI-2\"}]");
        var target = NewProject("target");

        var parent = BacklogCommands.Import(new ImportBacklogRequest(target, V, parentLoop));
        var blocker = BacklogCommands.Import(new ImportBacklogRequest(target, V, blockerLoop));

        Assert.Equal("backlog.cycle", Code(parent));
        Assert.Equal("backlog.cycle", Code(blocker));
        AssertNothingWritten(target);
        Assert.True(BacklogCommands.Import(new ImportBacklogRequest(target, V, valid)).Succeeded);
    }

    [Fact]
    public void ImportOfAValidFileStoresEverythingTogether()
    {
        var valid = ValidExport();
        var target = NewProject("target");

        var outcome = BacklogCommands.Import(new ImportBacklogRequest(target, V, valid));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal((1, 3, 0), (outcome.Value!.Labels, outcome.Value.Imported, outcome.Value.Unchanged));
        Assert.Equal(["area:noun"], Show(target, "BI-1").Labels);
        Assert.Equal("BI-1", Show(target, "BI-3").SupersededBy);
    }

    [Fact]
    public void ALoopInStoredRowsDoesNotOverflowTheStackAndABlockerBelowItsParentReads()
    {
        var project = NewProject();
        Add(project, "a");
        Add(project, "b", parent: "BI-1", blockedBy: ["BI-1"]);

        Assert.True(Show(project, "BI-1").Rollup is { Total: 1 });
        Assert.True(Show(project, "BI-2").Blocked);

        using (var database = ProjectMotifDatabase.Open(project))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE BacklogItems SET ParentId = 'BI-2' WHERE ItemId = 'BI-1';";
            command.ExecuteNonQuery();
        }

        Assert.Equal(2, BacklogCommands.List(new ListBacklogRequest(project, V)).Value!.Total);
        Assert.Equal("BI-2", Show(project, "BI-1").Parent);
        Assert.True(BacklogCommands.Export(new ExportBacklogRequest(project, V, Path.Combine(_root, "loop.jsonl")), TestActors.Person).Succeeded);
    }

    [Fact]
    public async Task TwoWritersAddingAtOnceNeverShareAnId()
    {
        var project = NewProject();
        Add(project, "first");
        var ids = new System.Collections.Concurrent.ConcurrentBag<string>();
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var writers = Enumerable.Range(0, 2).Select(writer => Task.Run(() =>
        {
            for (var n = 0; n < 15; n++)
            {
                var outcome = BacklogCommands.Add(new AddBacklogItemRequest(project, V, $"w{writer}-{n}"), TestActors.Person);
                if (outcome.Succeeded) ids.Add(outcome.Value!.Item.Id);
                else failures.Add(outcome.Refusal?.Message ?? "refused");
            }
        })).ToArray();
        await Task.WhenAll(writers);

        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(ids.Count + 1, BacklogCommands.List(new ListBacklogRequest(project, V)).Value!.Total);
        Assert.Empty(failures);
    }

    [Fact]
    public void AnItemWithAnOpenChildReadsDoneWhenItsResolvingProposalIsApplied()
    {
        var project = NewProject();
        Add(project, "parent");
        Add(project, "child", parent: "BI-1");
        var proposal = Proposal(project, "fix", "applied");

        Assert.True(Link(project, "BI-1", resolvedBy: proposal).Succeeded);

        var parent = Show(project, "BI-1");
        Assert.Equal(("closed", "done"), (parent.Status, parent.Outcome));
        Assert.Equal(1, parent.Rollup!.Open);
    }

    [Fact]
    public void ImportRefusesAFileThatIsNotABacklogExport()
    {
        var project = NewProject();
        var file = Path.Combine(_root, "bad.jsonl");
        File.WriteAllText(file, "{\"hello\":1}\n");

        Assert.Equal("backlog.file-invalid", Code(BacklogCommands.Import(new ImportBacklogRequest(project, V, file))));
    }

    [Theory]
    [InlineData("draft", "open", "draft", null)]
    [InlineData("proposed", "open", "proposed", null)]
    [InlineData("applied", "closed", null, "done")]
    [InlineData("rejected", "open", null, null)]
    [InlineData("withdrawn", "open", null, null)]
    [InlineData("deferred", "open", null, null)]
    [InlineData("superseded", "open", null, null)]
    public void StateIsReadOffTheProposalThatResolvesTheItem(string proposalStatus, string status, string? stage, string? outcome)
    {
        var project = NewProject();
        Add(project, "Plural -ti");
        var proposal = Proposal(project, "plural-ti", proposalStatus);
        Assert.True(Link(project, "BI-1", resolvedBy: proposal).Succeeded);

        var item = Show(project, "BI-1");

        Assert.Equal((status, stage, outcome), (item.Status, item.Stage, item.Outcome));
        Assert.Contains(item.Links, link => link.Kind == "resolves" && link.Ref == proposal);
    }

    [Fact]
    public void ADraftNameResolvesToItsProposalAndADiscardedDraftReadsOpenAgain()
    {
        var project = NewProject();
        Add(project, "Plural -ti");
        var id = Proposal(project, "my-draft", "draft");
        Assert.True(Link(project, "BI-1", resolvedBy: "my-draft").Succeeded);
        Assert.Equal("draft", Show(project, "BI-1").Stage);

        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).DiscardDraft("my-draft");

        Assert.Null(Show(project, "BI-1").Stage);
        Assert.Equal("open", Show(project, "BI-1").Status);
        Assert.NotNull(id);
    }

    [Fact]
    public void ApplyingTheResolvingProposalMakesTheItemDoneWithoutAnyWriteHere()
    {
        var project = NewProject();
        Add(project, "Plural -ti");
        var id = Proposal(project, "plural", "proposed");
        Link(project, "BI-1", resolvedBy: id);
        string Updated() => Show(project, "BI-1").UpdatedUtc;
        var before = Updated();

        using (var database = ProjectMotifDatabase.Open(project))
            new ProposalRepository(database).SetStatus(CanonicalId.Parse(id), "applied", null);

        Assert.Equal("done", Show(project, "BI-1").Outcome);
        Assert.Equal(before, Updated());
    }

    [Fact]
    public void AParentRollsUpItsChildrenAndBlockedOnesAreCounted()
    {
        var project = NewProject();
        Add(project, "parent");
        for (var i = 0; i < 4; i++) Add(project, "child" + i, parent: "BI-1");
        Close(project, "BI-2", done: true);
        Close(project, "BI-3", answer: "yes");
        Link(project, "BI-4", blockedBy: "pangloss#1");

        var parent = Show(project, "BI-1");

        Assert.Equal("1 of 4 done, 1 answered, 1 blocked", parent.Rollup!.Text);
        Assert.Equal(["BI-2", "BI-3", "BI-4", "BI-5"], parent.Children);
        Assert.Equal(2, Show(project, "BI-3").Position);
    }

    [Fact]
    public void ABlockedFlagClearsWhenTheBlockingItemCloses()
    {
        var project = NewProject();
        Add(project, "blocker");
        Add(project, "blocked", blockedBy: ["BI-1"]);
        Assert.True(Show(project, "BI-2").Blocked);

        Close(project, "BI-1", done: true);

        Assert.False(Show(project, "BI-2").Blocked);
        Assert.Empty(BacklogCommands.List(new ListBacklogRequest(project, V, Blocked: true)).Value!.Items);
    }

    [Fact]
    public void AnExternalBlockerStaysUntilItIsUnlinked()
    {
        var project = NewProject();
        Add(project, "blocked", blockedBy: ["pangloss#891"]);
        Assert.True(Show(project, "BI-1").Blocked);

        Assert.True(BacklogCommands.Unlink(new UnlinkBacklogItemRequest(project, V, "BI-1", BlockedBy: "pangloss#891"), TestActors.Person).Succeeded);

        Assert.False(Show(project, "BI-1").Blocked);
    }

    [Fact]
    public void ANeedsDecisionLinkNeverBlocksAndIsClearedWithItsAnswerKept()
    {
        var project = NewProject();
        Add(project, "parent");
        Add(project, "child", parent: "BI-1");
        Assert.True(Link(project, "BI-2", needsDecision: "owner", ask: "Keep the long vowel?").Succeeded);

        var child = Show(project, "BI-2");
        Assert.False(child.Blocked);
        Assert.Equal("open", child.Status);
        Assert.False(Show(project, "BI-1").Rollup!.Blocked > 0);
        Assert.Equal(["BI-2"], BacklogCommands.List(new ListBacklogRequest(project, V, NeedsDecision: "owner")).Value!.Items.Select(i => i.Id));
        Assert.Empty(BacklogCommands.List(new ListBacklogRequest(project, V, NeedsDecision: "lead")).Value!.Items);
        Assert.Single(BacklogCommands.List(new ListBacklogRequest(project, V, NeedsDecision: "any")).Value!.Items);

        Assert.True(BacklogCommands.Unlink(new UnlinkBacklogItemRequest(project, V, "BI-2", NeedsDecision: "owner", Answer: "Yes."), TestActors.Person).Succeeded);

        var decided = Show(project, "BI-2").Links.Single(link => link.Kind == "needs-decision");
        Assert.True(decided.Cleared);
        Assert.Equal("Yes.", decided.Answer);
        Assert.Empty(BacklogCommands.List(new ListBacklogRequest(project, V, NeedsDecision: "any")).Value!.Items);
    }

    [Fact]
    public void ANeedsDecisionLinkNeedsAQuestion()
    {
        var project = NewProject();
        Add(project, "item");

        Assert.Equal("backlog.invalid", Code(Link(project, "BI-1", needsDecision: "owner")));
    }

    [Fact]
    public void ClosingNeedsExactlyOneOutcome()
    {
        var project = NewProject();
        Add(project, "item");

        Assert.Equal("backlog.close-outcome-required", Code(Close(project, "BI-1")));
        Assert.Equal("backlog.invalid", Code(Close(project, "BI-1", done: true, answer: "x")));
        Assert.Equal("backlog.invalid", Code(Close(project, "BI-1", answer: "x", supersededBy: "BI-1")));
    }

    [Fact]
    public void EachCloseOutcomeIsRecordedAndFiltersFindIt()
    {
        var project = NewProject();
        for (var i = 0; i < 4; i++) Add(project, "item" + i, question: i == 1);
        Close(project, "BI-1", done: true);
        Close(project, "BI-2", answer: "No.", guide: "gdr-48");
        Close(project, "BI-3", drop: "Covered", mergedInto: "BI-1");

        Assert.Equal("done", Show(project, "BI-1").Outcome);
        var answered = Show(project, "BI-2");
        Assert.Equal(("answered", "No.", "GDR-48"), (answered.Outcome, answered.Answer, answered.ClosedGuide));
        var dropped = Show(project, "BI-3");
        Assert.Equal(("dropped", "Covered", "BI-1"), (dropped.Outcome, dropped.DropReason, dropped.MergedInto));
        string[] Ids(ListBacklogRequest request) => BacklogCommands.List(request).Value!.Items.Select(i => i.Id).ToArray();
        Assert.Equal(["BI-4"], Ids(new ListBacklogRequest(project, V, Open: true)));
        Assert.Equal(["BI-1", "BI-2", "BI-3"], Ids(new ListBacklogRequest(project, V, Closed: true)));
        Assert.Equal(["BI-3"], Ids(new ListBacklogRequest(project, V, Outcome: "dropped")));
        Assert.Equal(["BI-2"], Ids(new ListBacklogRequest(project, V, Question: true)));
    }

    [Fact]
    public void AClosedItemIsNotClosedAgain()
    {
        var project = NewProject();
        Add(project, "item");
        Close(project, "BI-1", done: true);

        Assert.Equal("backlog.already-closed", Code(Close(project, "BI-1", answer: "x")));
    }

    [Fact]
    public void AParentWithAnOpenChildCannotCloseUnlessADropCascades()
    {
        var project = NewProject();
        Add(project, "parent");
        Add(project, "child", parent: "BI-1");

        Assert.Equal("backlog.parent-open-child", Code(Close(project, "BI-1", done: true)));
        Assert.Equal("backlog.parent-open-child", Code(Close(project, "BI-1", drop: "no")));
        Assert.True(Close(project, "BI-1", drop: "no", cascade: true).Succeeded);
        Assert.Equal("dropped", Show(project, "BI-2").Outcome);
    }

    [Fact]
    public void AParentMayCloseOnceEveryChildIsClosed()
    {
        var project = NewProject();
        Add(project, "parent");
        Add(project, "child", parent: "BI-1");
        Close(project, "BI-2", done: true);

        Assert.True(Close(project, "BI-1", done: true).Succeeded);
    }

    [Fact]
    public void AParentCycleIsRefused()
    {
        var project = NewProject();
        Add(project, "a");
        Add(project, "b", parent: "BI-1");

        Assert.Equal("backlog.cycle", Code(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-1", Parent: "BI-2"), TestActors.Person)));
        Assert.Equal("backlog.cycle", Code(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-1", Parent: "BI-1"), TestActors.Person)));
    }

    [Fact]
    public void ABlockedByCycleIsRefused()
    {
        var project = NewProject();
        Add(project, "a");
        Add(project, "b", blockedBy: ["BI-1"]);
        Add(project, "c", blockedBy: ["BI-2"]);

        Assert.Equal("backlog.cycle", Code(Link(project, "BI-1", blockedBy: "BI-3")));
        Assert.Equal("backlog.cycle", Code(Link(project, "BI-1", blockedBy: "BI-1")));
    }

    [Fact]
    public void AnUnknownItemOrLabelIsRefusedWithItsCode()
    {
        var project = NewProject();
        Add(project, "a");

        Assert.Equal("backlog.not-found", Code(BacklogCommands.Show(new ShowBacklogItemRequest(project, V, "BI-9"))));
        Assert.Equal("backlog.not-found", Code(Link(project, "BI-1", blockedBy: "BI-9")));
        Assert.Equal("backlog.label-unknown", Code(BacklogCommands.AddLabels(new AddBacklogLabelRequest(project, V, "BI-1", ["nope"]), TestActors.Person)));
        Assert.Equal("backlog.invalid", Code(BacklogCommands.Add(new AddBacklogItemRequest(project, V, " "), TestActors.Person)));
    }

    [Fact]
    public void LabelsAreDefinedAddedRemovedCountedAndFiltered()
    {
        var project = NewProject();
        Add(project, "a");
        Add(project, "b");
        BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(project, V, "area:noun", "Nouns"));
        BacklogCommands.AddLabels(new AddBacklogLabelRequest(project, V, "BI-1", ["area:noun"]), TestActors.Person);
        BacklogCommands.AddLabels(new AddBacklogLabelRequest(project, V, "BI-2", ["area:noun"]), TestActors.Person);
        BacklogCommands.RemoveLabels(new RemoveBacklogLabelRequest(project, V, "BI-2", ["area:noun"]), TestActors.Person);

        var labels = BacklogCommands.ListLabels(new ListBacklogLabelsRequest(project, V)).Value!.Labels;

        Assert.Equal(("area:noun", "Nouns", 1), (labels[0].Name, labels[0].Description, labels[0].Items));
        Assert.Equal(["BI-1"], BacklogCommands.List(new ListBacklogRequest(project, V, Label: "area:noun")).Value!.Items.Select(i => i.Id));
    }

    [Fact]
    public void FoundDuringLinksCanBeListedSoTheRigCanCheckACitedItem()
    {
        var project = NewProject();
        Add(project, "work");
        Add(project, "found while working");
        var proposal = Proposal(project, "plural", "proposed");
        Assert.True(Link(project, "BI-2", foundDuring: "BI-1").Succeeded);
        Assert.True(Link(project, "BI-2", foundDuring: proposal).Succeeded);

        Assert.Equal(["BI-2"], BacklogCommands.List(new ListBacklogRequest(project, V, Open: true, FoundDuring: "BI-1")).Value!.Items.Select(i => i.Id));
        Assert.Equal(["BI-2"], BacklogCommands.List(new ListBacklogRequest(project, V, Open: true, FoundDuring: proposal)).Value!.Items.Select(i => i.Id));
        Close(project, "BI-2", done: true);
        Assert.Empty(BacklogCommands.List(new ListBacklogRequest(project, V, Open: true, FoundDuring: "BI-1")).Value!.Items);
    }

    [Fact]
    public void AnAgentChangesOnlyItsOwnItemsAndItsSessionIsRecorded()
    {
        var project = NewProject();
        Add(project, "a person's item");
        var agent = TestActors.McpAs("tam/agent/s42");
        var mine = Add(project, "an agent's item", actor: agent);
        Assert.Equal("backlog.not-yours", Code(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-1", Title: "x"), agent)));
        Assert.True(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-2", Title: "y"), agent).Succeeded);

        Assert.Equal(("s42", Actor.McpPrefix + "tam/agent/s42"), (mine.CreatedSession, mine.CreatedBy));
        Assert.True(BacklogCommands.Edit(new EditBacklogItemRequest(project, V, "BI-2", Title: "z"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ListPagesAndRefusesABadCursor()
    {
        var project = NewProject();
        for (var i = 0; i < 3; i++) Add(project, "i" + i);

        var page = BacklogCommands.List(new ListBacklogRequest(project, V, Limit: 2)).Value!;
        Assert.Equal((2, 3), (page.Items.Count, page.Total));
        Assert.Equal(["BI-3"], BacklogCommands.List(new ListBacklogRequest(project, V, Cursor: page.NextCursor, Limit: 2)).Value!.Items.Select(i => i.Id));
        Assert.Equal("paging.invalid", Code(BacklogCommands.List(new ListBacklogRequest(project, V, Cursor: "junk"))));
    }

    [Fact]
    public void ListGroupsByLabelPrefixInOrderWithMultipleNoneAndOpenBlockedTotals()
    {
        var project = NewProject();
        foreach (var label in new[] { "layer:phonology", "layer:lexicon", "layer:rules", "layer:fiddly", "layer:other", "area:noun" })
            Assert.True(BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(project, V, label, label)).Succeeded);
        Add(project, "phon open", labels: ["layer:phonology"]);
        Add(project, "phon blocked", labels: ["layer:phonology"], blockedBy: ["BI-1"]);
        var closedLex = Add(project, "lex done", labels: ["layer:lexicon"]);
        Assert.True(BacklogCommands.Close(new CloseBacklogItemRequest(project, V, closedLex.Id, Done: true), TestActors.Person).Succeeded);
        Add(project, "other layer", labels: ["layer:other"]);
        Add(project, "two layers", labels: ["layer:rules", "layer:fiddly"]);
        Add(project, "no layer", labels: ["area:noun"]);

        var response = BacklogCommands.List(new ListBacklogRequest(project, V, Limit: 2, GroupBy: "layer:")).Value!;

        Assert.Equal(6, response.Total);
        Assert.Equal(5, response.OpenTotal);
        Assert.Equal(1, response.BlockedTotal);
        Assert.Equal("layer:", response.GroupBy);
        Assert.Equal(
            [
                new BacklogGroupCount("layer:phonology", 2, 2, 1, 0),
                new BacklogGroupCount("layer:lexicon", 1, 0, 0, 1),
                new BacklogGroupCount("layer:rules", 0, 0, 0, 0),
                new BacklogGroupCount("layer:fiddly", 0, 0, 0, 0),
                new BacklogGroupCount("layer:other", 1, 1, 0, 0),
                new BacklogGroupCount("multiple", 1, 1, 0, 0),
                new BacklogGroupCount("none", 1, 1, 0, 0),
            ],
            response.Groups);
    }

    [Fact]
    public void ListRejectsBlankGroupByPrefix()
    {
        var project = NewProject();
        Assert.False(BacklogCommands.List(new ListBacklogRequest(project, V, GroupBy: "   ")).Succeeded);
    }

    [Fact]
    public void ListEmitsZeroOpenAndBlockedTotalsInJsonAndFoldsMixedCaseLayersAndBoundsGroups()
    {
        var project = NewProject();
        Assert.True(BacklogCommands.DefineLabel(new DefineBacklogLabelRequest(project, V, "Layer:phonology", "Mixed case")).Succeeded);
        var item = Add(project, "closed phon", labels: ["Layer:phonology"]);
        Assert.True(BacklogCommands.Close(new CloseBacklogItemRequest(project, V, item.Id, Done: true), TestActors.Person).Succeeded);

        var closed = BacklogCommands.List(new ListBacklogRequest(project, V, Closed: true, GroupBy: "layer:")).Value!;
        var json = System.Text.Json.JsonSerializer.Serialize(closed, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(0, document.RootElement.GetProperty("openTotal").GetInt32());
        Assert.Equal(0, document.RootElement.GetProperty("blockedTotal").GetInt32());
        Assert.Equal(1, closed.Groups!.Count(group => string.Equals(group.Group, "layer:phonology", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, closed.Groups!.Single(group => group.Group == "layer:phonology").Closed);

        var manyProject = NewProject("many-groups");
        var seed = new StringBuilder();
        seed.Append(JsonSerializer.Serialize(new { kind = "header", schema = 1 })).Append('\n');
        for (var i = 0; i < 120; i++)
        {
            var label = $"area:group-{i:D3}-with-a-descriptive-suffix";
            seed.Append(JsonSerializer.Serialize(new { kind = "label", name = label, description = label })).Append('\n');
        }
        for (var i = 0; i < 120; i++)
        {
            var label = $"area:group-{i:D3}-with-a-descriptive-suffix";
            seed.Append(JsonSerializer.Serialize(new
            {
                kind = "item",
                id = $"BI-{i + 1}",
                title = $"item-{i:D3}",
                position = i + 1,
                labels = new[] { label },
            })).Append('\n');
        }
        var seedFile = Path.Combine(_root, "many-groups.jsonl");
        File.WriteAllText(seedFile, seed.ToString());
        Assert.True(BacklogCommands.Import(new ImportBacklogRequest(manyProject, V, seedFile)).Succeeded);

        var bounded = BacklogCommands.List(new ListBacklogRequest(manyProject, V, Limit: 1, GroupBy: "area:")).Value!;
        Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(bounded) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
        Assert.True(bounded.GroupsOmitted > 0);
        Assert.True(bounded.Groups!.Count + bounded.GroupsOmitted == 122);
    }
}
