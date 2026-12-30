using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The subjects read the seeded project at a grammar file and answer the pinned row shapes.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SubjectQueryTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _file = pristine.CopyProjectFile();

    public void Dispose() { }

    private JsonObject Read(string subject, string? where = null, string? select = null, string? group = null, string? having = null, int limit = 25)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + _file, where, select, group, having, Limit: limit), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Fact]
    public void EntriesCarryTheDefaultKeysAndTheFirstGloss()
    {
        var answer = Read("entries");
        var first = answer["rows"]!.AsArray().Select(row => row!.AsObject())
            .Single(row => row["id"]!.GetValue<string>() == CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value);
        Assert.Equal(["id", "headword", "morphType", "category", "class", "gloss", "hasGloss", "usedBy"], first.Select(pair => pair.Key));
        Assert.Equal(SeededProject.FirstGloss, first["gloss"]!.GetValue<string>());
        Assert.True(first["hasGloss"]!.GetValue<bool>());
        Assert.Equal(0, first["usedBy"]!.GetValue<int>());
        Assert.Equal("file:" + _file, answer["at"]!.GetValue<string>());
    }

    [Fact]
    public void BibliographyAndSourceAreColumnsAndWhereFiltersThemWithATilde()
    {
        string file;
        BibliographySeed seed;
        using (var cache = pristine.NewScratch())
        {
            seed = BibliographySeed.Add(cache);
            new FwDataProjectLoader().SavePrivate(cache);
            file = cache.ProjectId.Path;
        }

        JsonArray Rows(string subject, string where, string select)
        {
            var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + file, where, select, null, null, Limit: 25), TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return outcome.Value!["rows"]!.AsArray();
        }

        var entry = Assert.Single(Rows("entries", "bibliography ~ \"kaikki@\"", "id,bibliography"))!.AsObject();
        Assert.Equal(CanonicalId.FromGuid(seed.EntryId).Value, entry["id"]!.GetValue<string>());
        Assert.Equal(BibliographySeed.EntryBibliography, entry["bibliography"]!.GetValue<string>());
        Assert.Null(Rows("entries", "id is " + CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value, "bibliography")[0]!["bibliography"]);
        var sense = Assert.Single(Rows("senses", "source ~ \"sense source\"", "id,bibliography,source"))!.AsObject();
        Assert.Equal(BibliographySeed.SenseBibliography, sense["bibliography"]!.GetValue<string>());
        Assert.Equal(BibliographySeed.SenseSource, sense["source"]!.GetValue<string>());
    }

    [Fact]
    public void SensesShowTheirDefinitionInTheSameWritingSystemAsTheGloss()
    {
        string file;
        Guid both, otherOnly;
        using (var cache = pristine.NewScratch())
        {
            SIL.LCModel.Core.WritingSystems.CoreWritingSystemDefinition german = null!;
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.ServiceLocator.WritingSystemManager.GetOrSet("de", out german);
                cache.ServiceLocator.WritingSystems.AddToCurrentAnalysisWritingSystems(german);
                var senses = cache.ServiceLocator.GetInstance<SIL.LCModel.ILexSenseRepository>().AllInstances().OrderBy(sense => sense.Guid).ToArray();
                senses[0].Definition.set_String(cache.DefaultAnalWs, "first definition");
                senses[0].Definition.set_String(german.Handle, "erste Bedeutung");
                senses[1].Definition.set_String(german.Handle, "nur deutsch");
            });
            var all = cache.ServiceLocator.GetInstance<SIL.LCModel.ILexSenseRepository>().AllInstances().OrderBy(sense => sense.Guid).ToArray();
            (both, otherOnly) = (all[0].Guid, all[1].Guid);
            new FwDataProjectLoader().SavePrivate(cache);
            file = cache.ProjectId.Path;
        }

        JsonArray Rows(string where)
        {
            var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "senses", "file:" + file, where, "id,definition", null, null, Limit: 25), TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return outcome.Value!["rows"]!.AsArray();
        }

        var first = Assert.Single(Rows("definition ~ \"first definition\""))!.AsObject();
        Assert.Equal(CanonicalId.FromGuid(both).Value, first["id"]!.GetValue<string>());
        Assert.Equal("first definition", first["definition"]!.GetValue<string>());
        var second = Assert.Single(Rows("id is " + CanonicalId.FromGuid(otherOnly).Value))!.AsObject();
        Assert.Equal("nur deutsch", second["definition"]!.GetValue<string>());
    }

    [Fact]
    public void CreatedAndModifiedColumnsSelectFilterAndSortEntries()
    {
        var earlierCreated = new DateTime(2026, 1, 10, 8, 0, 0, DateTimeKind.Utc);
        var laterCreated = new DateTime(2026, 3, 20, 12, 30, 0, DateTimeKind.Utc);
        var earlierModified = new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc);
        var laterModified = new DateTime(2026, 4, 5, 16, 45, 0, DateTimeKind.Utc);
        var firstId = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        var secondId = CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value;
        string file;
        using (var cache = pristine.NewScratch())
        {
            SIL.LCModel.Infrastructure.UndoableUnitOfWorkHelper.Do("set dates", "unset dates", cache.ActionHandlerAccessor, () =>
            {
                var first = (SIL.LCModel.ILexEntry)cache.ServiceLocator.ObjectRepository.GetObject(pristine.Seed.FirstEntryId);
                var second = (SIL.LCModel.ILexEntry)cache.ServiceLocator.ObjectRepository.GetObject(pristine.Seed.SecondEntryId);
                first.DateCreated = earlierCreated;
                first.DateModified = laterModified;
                second.DateCreated = laterCreated;
                second.DateModified = earlierModified;
            });
            new FwDataProjectLoader().SavePrivate(cache);
            file = cache.ProjectId.Path;
        }

        JsonArray Rows(string? where = null, string? sort = null)
        {
            var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + file, where, "id,created,modified", null, null, Sort: sort, Limit: 25), TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return outcome.Value!["rows"]!.AsArray();
        }

        var afterCreated = Rows(where: "created after 2026-02-01");
        Assert.Equal(secondId, Assert.Single(afterCreated)!["id"]!.GetValue<string>());
        Assert.Equal("2026-03-20T12:30:00Z", afterCreated[0]!["created"]!.GetValue<string>());
        Assert.Equal("2026-02-01T09:00:00Z", afterCreated[0]!["modified"]!.GetValue<string>());

        var beforeCreated = Rows(where: "created before 2026-02-01");
        Assert.Equal(firstId, Assert.Single(beforeCreated)!["id"]!.GetValue<string>());
        Assert.Equal("2026-01-10T08:00:00Z", beforeCreated[0]!["created"]!.GetValue<string>());
        Assert.Equal("2026-04-05T16:45:00Z", beforeCreated[0]!["modified"]!.GetValue<string>());

        var bothIds = $"id in {firstId},{secondId}";
        Assert.Equal([firstId, secondId], Rows(where: bothIds, sort: "created").Select(row => row!["id"]!.GetValue<string>()));
        Assert.Equal([secondId, firstId], Rows(where: bothIds, sort: "created:desc").Select(row => row!["id"]!.GetValue<string>()));
        Assert.Equal([firstId, secondId], Rows(where: bothIds, sort: "modified:desc").Select(row => row!["id"]!.GetValue<string>()));
        Assert.Equal(firstId, Assert.Single(Rows(where: $"{bothIds} and modified after 2026-03-01"))!["id"]!.GetValue<string>());
    }

    [Fact]
    public void AnIdListKeepsTheNamedEntriesWithTheirMorphType()
    {
        var all = Read("entries")["rows"]!.AsArray().Select(row => row!.AsObject()).ToArray();
        Assert.True(all.Length >= 2);
        var ids = all.Take(2).Select(row => row["id"]!.GetValue<string>()).ToArray();
        var rows = Read("entries", where: $"id in {string.Join(", ", ids)}")["rows"]!.AsArray();
        Assert.Equal(ids.Order(), rows.Select(row => row!["id"]!.GetValue<string>()).Order());
        Assert.All(rows, row => Assert.True(row!.AsObject().ContainsKey("morphType")));
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void EntriesWithSensesFormsAndMsasEmbedTheirRowsWithoutTheEntry()
    {
        var answer = Read("entries", where: "headword is " + SeededProject.FirstForm, select: "id,+senses,+forms,+msas,+guid");
        var row = answer["rows"]![0]!.AsObject();
        Assert.Equal(["id", "senses", "forms", "msas", "guid"], row.Select(pair => pair.Key));
        Assert.Equal(["id", "msa", "gloss", "outline", "guid"], row["senses"]![0]!.AsObject().Select(pair => pair.Key));
        Assert.Equal(["id", "form", "kind", "morphType", "environments", "classes", "stemName", "guid"], row["forms"]![0]!.AsObject().Select(pair => pair.Key));
        Assert.Equal("lexeme", row["forms"]![0]!["kind"]!.GetValue<string>());
        Assert.Equal(["id", "kind", "category", "class", "slots", "features", "exceptionFeatures", "guid"], row["msas"]![0]!.AsObject().Select(pair => pair.Key));
        Assert.Equal("stem", row["msas"]![0]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void MsasAndSensesNameTheirEntry()
    {
        var entryId = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
        var msa = Read("msas", where: "entry is " + entryId)["rows"]![0]!.AsObject();
        Assert.Equal(["id", "entry", "kind", "category", "class", "slots", "features", "exceptionFeatures"], msa.Select(pair => pair.Key));
        var sense = Read("senses", where: "entry is " + entryId)["rows"]![0]!.AsObject();
        Assert.Equal(["id", "entry", "msa", "gloss", "outline"], sense.Select(pair => pair.Key));
        Assert.Equal(msa["id"]!.GetValue<string>(), sense["msa"]!.GetValue<string>());
        Assert.Equal(SeededProject.FirstGloss, sense["gloss"]!.GetValue<string>());
    }

    [Fact]
    public void AGroupCountsRowsAndHavingKeepsTheLargeGroups()
    {
        var groups = Read("senses", group: "entry", having: "count > 0")["groups"]!.AsArray();
        Assert.True(groups.Count >= 2);
        Assert.All(groups, group => Assert.True(group!["count"]!.GetValue<int>() >= 1));
        Assert.Empty(Read("senses", group: "entry", having: "count > 1000")["groups"]!.AsArray());
    }

    [Fact]
    public void ObjectsListGrammarObjectsByClassAndUsesNameTheirReferrers()
    {
        var categories = Read("objects", where: "class is part_of_speech")["rows"]!.AsArray();
        Assert.Contains(categories, row => row!["id"]!.GetValue<string>() == CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value);
        Assert.Equal(["id", "class", "label", "graphemes", "abbreviation", "slots", "uses"], categories[0]!.AsObject().Select(pair => pair.Key));
        var uses = Read("uses", where: "target is " + CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value)["rows"]!.AsArray();
        Assert.NotEmpty(uses);
        Assert.All(uses, row => Assert.Equal("part_of_speech", row!["targetKind"]!.GetValue<string>()));
        Assert.Contains(uses, row => row!["userKind"]!.GetValue<string>() == "MoStemMsa");
    }

    [Fact]
    public void OutWritesRowsWithAReceiptAndRefusesToOverwrite()
    {
        var path = MachineScope.UniqueScratch("", ".tsv");
        try
        {
            var request = new SubjectQueryRequest(null, "senses", "file:" + _file, Select: "id,gloss", Out: path);
            var receipt = SubjectQueryCommand.Run(request, TestActors.Person).Value!["out"]!.AsObject();
            var lines = File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("id\tgloss", lines[0]);
            Assert.Equal(lines.Length - 1, receipt["rows"]!.GetValue<int>());
            Assert.Equal("sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
                receipt["sha256"]!.GetValue<string>());
            Assert.False(SubjectQueryCommand.Run(request, TestActors.Person).Succeeded);
            Assert.True(SubjectQueryCommand.Run(request with { Force = true }, TestActors.Person).Succeeded);
            Assert.False(SubjectQueryCommand.Run(request with { Group = "entry", Force = true }, TestActors.Person).Succeeded);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ABatchAnswersEachLineAndRefusesABadOneInPlace()
    {
        var slots = new[]
        {
            SubjectQueryCommand.ParseBatchLine(1, "{\"where\":\"headword is " + SeededProject.FirstForm + "\"}", "entries"),
            SubjectQueryCommand.ParseBatchLine(2, "{\"nope\":1}", "entries"),
            SubjectQueryCommand.ParseBatchLine(3, "{\"subject\":\"senses\",\"limit\":1}", "entries"),
        };
        var lines = SubjectQueryCommand.RunBatch(null, "file:" + _file, slots, TestActors.Person).Value!;
        Assert.Single(lines[0]["result"]!["rows"]!.AsArray());
        Assert.Equal("query.invalid", lines[1]["refusal"]!["code"]!.GetValue<string>());
        Assert.Equal("senses", lines[2]["result"]!["subject"]!.GetValue<string>());
    }

    [Fact]
    public void QuerySensesReportsActiveBaselineRefreshAsRetrySafeInsteadOfMissingBaseline()
    {
        using var database = SIL.Motif.Tests.TestFixtures.ProjectMotifDatabase.Open(_file);
        var workspaceKey = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(database.Project);
        var idle = SubjectQueryCommand.Run(new SubjectQueryRequest(_file, "senses", "baseline"), TestActors.Person);
        Assert.False(idle.Succeeded);
        Assert.Equal("query.state-unavailable", idle.Refusal!.Code);
        Assert.False(SIL.Motif.Contract.Responses.FailureEnvelope.IsRetrySafe(idle.Refusal.Reason));
        Assert.Contains("no Baseline yet", idle.Refusal.Message, StringComparison.Ordinal);

        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(database);
        var created = jobs.Create("job-refresh-queued", workspaceKey, SIL.Motif.Commands.JobCommands.BaselineRefreshKind, "{}",
            SIL.Motif.Worker.Jobs.JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));

        var queued = SubjectQueryCommand.Run(new SubjectQueryRequest(_file, "senses", "baseline"), TestActors.Person);
        Assert.False(queued.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.BaselineBusy, queued.Refusal!.Code);
        Assert.True(SIL.Motif.Contract.Responses.FailureEnvelope.IsRetrySafe(queued.Refusal.Reason));
        Assert.Contains("job-refresh-queued", queued.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("queued", queued.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no Baseline yet", queued.Refusal.Message, StringComparison.Ordinal);

        jobs.Transition(created, SIL.Motif.Contract.Jobs.JobStatus.Running);

        var running = SubjectQueryCommand.Run(new SubjectQueryRequest(_file, "senses", "baseline"), TestActors.Person);
        Assert.False(running.Succeeded);
        Assert.Equal(SIL.Motif.Contract.Commands.RefusalCodes.BaselineBusy, running.Refusal!.Code);
        Assert.True(SIL.Motif.Contract.Responses.FailureEnvelope.IsRetrySafe(running.Refusal.Reason));
        Assert.Contains("job-refresh-queued", running.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("running", running.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no Baseline yet", running.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("job-refresh-queued", running.Refusal.Facts["jobId"]);
    }

    [Theory]
    [InlineData("entries", "nope is x")]
    [InlineData("senses", "gloss ~ (")]
    public void ABadWhereIsRefusedWithATypedCode(string subject, string where)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + _file, where), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.StartsWith("query.", outcome.Refusal!.Code);
    }
}
