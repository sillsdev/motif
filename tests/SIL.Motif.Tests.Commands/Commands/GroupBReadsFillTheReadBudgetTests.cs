using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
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
/// <c>progress</c> with no limit answers a page that fills the 8 KB read
/// budget by construction and pages by cursor to every row; a limit given is exact (part of #398). Each seeds far more rows than one
/// 8 KB page can hold, so a fixed row count cannot pass.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class GroupBReadsFillTheReadBudgetTests(PristineProjectFixture pristine)
{
    private const int Rows = 150;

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
}
