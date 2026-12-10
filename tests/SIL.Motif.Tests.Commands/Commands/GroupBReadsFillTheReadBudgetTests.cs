using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>progress</c>, <c>phonology-examples list</c>, <c>show</c> and <c>results</c> with no limit answer a page that fills the 8 KB read
/// budget by construction and page by cursor to every row; a limit given is exact (part of #398). Each seeds far more rows than one
/// 8 KB page can hold, so a fixed row count cannot pass.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GroupBReadsFillTheReadBudgetTests(PristineProjectFixture pristine)
{
    private const int Rows = 150;
    private static readonly string BareHash = new('a', 64);

    [Fact]
    public void ProgressPassagesWithNoLimitFitTheBudgetNameTheTotalAndPageToEveryText()
    {
        var path = pristine.CopyProjectFile();
        var texts = Enumerable.Range(0, Rows).Select(index => new ProgressText(Guid.NewGuid(), "Text number " + index + " " + new string('t', 40),
            [new ProgressIncidence(Guid.NewGuid(), null, "en", "word" + index, "unmeasured", "parser-evidence-unavailable", 1)],
            new Dictionary<string, int>())).ToList();
        var seeded = ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            ProgressRepository.Publish(connection, transaction, new ProgressProjection(texts), "content/copy", "judgement/copy",
                File.GetLastWriteTimeUtc(path));
            transaction.Commit();
            return CommandOutcome<string>.Success("seeded");
        });
        Assert.True(seeded.Succeeded, seeded.Refusal?.Message);

        var seen = new List<Guid>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts"), "passages", Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) <= ReadBudget.Bytes, "a progress page with no limit must fit 8 KB");
            Assert.Equal(Rows, page.Value!.Total);
            seen.AddRange(page.Value.Rows.Select(row => row.Id));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "150 Texts must not fit one 8 KB page");
        Assert.Equal(texts.Select(text => text.Id).Order(), seen.Order());
        Assert.Equal(9, ProgressQuery.Query(new ProgressRequest(path, new ProgressScope("texts"), "passages", 9)).Value!.Rows.Count);
    }

    [Fact]
    public void PhonologyExamplesListShowAndResultsWithNoLimitFitTheBudgetAndPageToEveryRow()
    {
        var path = pristine.CopyProjectFile();
        var ids = Enumerable.Range(0, Rows).Select(index => "example" + index.ToString("D3")).ToArray();
        var saved = PhonologyExampleCommands.Save(new SavePhonologyExamplesRequest(path, "Set",
            [.. ids.Select(id => new PhonologyExample(id, "a-ku-" + id, ["e-ki", "e-ka", "o-ku"],
                new PhonologyGenerationContext.HcXmlEntry("entry-17"), new CitationView("Field notes " + new string('c', 60), "example " + id)))]));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        var revision = saved.Value!.ExampleSet;
        for (var set = 0; set < 60; set++)
        {
            var more = PhonologyExampleCommands.Save(new SavePhonologyExamplesRequest(path, "Set " + set + " " + new string('n', 100),
                [new PhonologyExample("x", "a", ["b"], new PhonologyGenerationContext.HcXmlEntry("entry-17"))]));
            Assert.True(more.Succeeded, more.Refusal?.Message);
        }

        var listed = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = PhonologyExampleCommands.List(new ListPhonologyExamplesRequest(path, Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) <= ReadBudget.Bytes, "a list page with no limit must fit 8 KB");
            Assert.Equal(61, page.Value!.Total);
            listed.AddRange(page.Value.Items.Select(item => item.Revision.SetId));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1, "61 sets with long names must not fit one 8 KB page");
        Assert.Equal(61, listed.Distinct().Count());

        var shown = new List<string>();
        cursor = null;
        pages = 0;
        do
        {
            var page = PhonologyExampleCommands.Show(new ShowPhonologyExamplesRequest(path, revision.Revision.RevisionId, Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) <= ReadBudget.Bytes, "a show page with no limit must fit 8 KB");
            shown.AddRange(page.Value!.Items.Select(item => item.Id));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1, "150 examples must not fit one 8 KB page");
        Assert.Equal(ids.Order(StringComparer.Ordinal), shown.Order(StringComparer.Ordinal));
        Assert.Equal(6, PhonologyExampleCommands.Show(new ShowPhonologyExamplesRequest(path, revision.Revision.RevisionId, 6)).Value!.Items.Count);

        var assessmentId = StoreCheck(path, revision.Revision, ids);
        var results = new List<string>();
        cursor = null;
        pages = 0;
        do
        {
            var page = PhonologyExampleCommands.Results(new PhonologyResultsRequest(path, assessmentId,
                new PhonologyResultsRead.Page(Cursor: cursor)));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            var summaries = Assert.IsType<PhonologyResultsPageResponse>(page.Value);
            Assert.True(ReadBudget.EmittedBytes(summaries) <= ReadBudget.Bytes, "a results page with no limit must fit 8 KB");
            results.AddRange(summaries.Items.Select(item => item.Example.Id));
            cursor = summaries.NextCursor;
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1, "150 result summaries must not fit one 8 KB page");
        Assert.Equal(ids, results);
    }

    private static string StoreCheck(string projectPath, PhonologyRevisionReference revision, string[] ids)
    {
        var baseline = new SIL.Motif.Contract.Baselines.BaselineToken("project", "sha256:" + new string('b', 64), "projection",
            "2026-01-01T00:00:00Z", "sha256:" + new string('c', 64));
        var limits = new PhonologyLimits(200, 100);
        var rows = ids.Select((id, index) => new PhonologyMeasuredRow(id,
            new PhonologyGenerationContext.HcXmlEntry("entry-17"), new PhonologyGenerationContext.HcXmlEntry("entry-17"),
            "a-ku-" + id, ["e-ki", "e-ka", "o-ku"], new PhonologyLimits(limits.WorkCap / (ulong)ids.Length + ((ulong)index < limits.WorkCap % (ulong)ids.Length ? 1UL : 0UL), limits.TimeoutMs),
            PhonologyDisposition.Agree, PhonologyCompletion.Complete, [true], "e-ki", null, 1, false, false, ["r1"], ["r1"], ["r1"]) { ParserWork = 1 }).ToArray();
        var measurement = new PhonologyMeasurement(BareHash, [new("WritingSystemStore/ws.ldml", BareHash)],
            new string('e', 64), new string('f', 64), "producer-build", new string('d', 64), BareHash, 1024, limits, 9, rows);
        var assessmentId = "assessment/phonology-budget";
        var record = new NewAssessmentRecord(assessmentId, null, null, "pangloss", "PhonologyExamples",
            ScopeCodec.Write(new StoredScope.PhonologyExamples(revision, limits)), "sha256:scope",
            new AssessmentSubject.PhonologyExamples(revision),
            System.Text.Json.JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "sha256:" + BareHash, null, null, null,
            new AssessmentRecordMaterial.PhonologyExamples(new PhonologyBaselineSource(baseline), limits,
                new PhonologyAssessmentOutcome.Produced(measurement)));
        ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            new AssessmentRepository(database).Record(record);
            return CommandOutcome<string>.Success("ok");
        });
        return assessmentId;
    }
}
