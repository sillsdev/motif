using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>list hypotheses</c>, <c>list requests</c> and <c>disposition list</c> with no limit answer a page that fills the 8 KB read budget
/// by construction, count the rows they leave out in <c>total</c>, and page by cursor to every row; a limit given is exact (part of #398).
/// </summary>
public sealed class ListReadsFillTheReadBudgetTests : IDisposable
{
    private const int Rows = 60;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-list-budget", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public ListReadsFillTheReadBudgetTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "lists.fwdata");
        File.WriteAllText(_project, "placeholder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void ListHypothesesWithNoLimitFitsTheBudgetNamesTheTotalAndPagesToEveryRow()
    {
        var expected = Enumerable.Range(0, Rows).Select(i => HypothesisCommands.Add(new AddHypothesisRequest(_project, "1.0",
            new HypothesisDraft("Stem-final d becomes r before -an.", "environment", "d>r", "none-found", Environment: "_ a" + i,
                Predictions: Enumerable.Range(0, 25).Select(n => $"form{n}").ToList(),
                Questions: [new HypothesisQuestionDraft("Is kadan a word?", "yes")]))).Value!.Hypothesis.HypothesisId).ToList();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = HypothesisCommands.List(new ListHypothesesRequest(_project, "1.0", Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) <= ReadBudget.Bytes);
            Assert.Equal(Rows, page.Value!.Total);
            seen.AddRange(page.Value.Hypotheses.Select(item => item.HypothesisId));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "sixty hypotheses must not fit one 8 KB page");
        Assert.Equal(expected.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(7, HypothesisCommands.List(new ListHypothesesRequest(_project, "1.0", Limit: 7)).Value!.Hypotheses.Count);
    }

    [Fact]
    public void ListRequestsWithNoLimitFitsTheBudgetNamesTheTotalAndPagesToEveryRow()
    {
        var expected = Enumerable.Range(0, Rows).Select(i => RequestCommands.Create(new CreateRequestRequest(_project, "1.0", "warning",
            "target-" + i, new string('m', 100) + i, new string('n', 400))).Value!.Request.RequestId).ToList();

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = RequestCommands.List(new ListRequestsRequest(_project, "1.0", Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) <= ReadBudget.Bytes);
            Assert.Equal(Rows, page.Value!.Total);
            seen.AddRange(page.Value.Requests.Select(item => item.RequestId));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "sixty Requests with notes must not fit one 8 KB page");
        Assert.Equal(expected.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(5, RequestCommands.List(new ListRequestsRequest(_project, "1.0", Limit: 5)).Value!.Requests.Count);
    }

    [Fact]
    public void DisposalListWithNoLimitFitsTheBudgetNamesTheTotalAndPagesToEveryRow()
    {
        var forms = Enumerable.Range(0, Rows).Select(i => "form" + i).ToList();
        var recorded = WordTypeDispositionCommands.Record(new DisposeWordFormsRequest(_project, "1.0", forms, "loan",
            new string('e', 300), RecordedBy: "ana"));
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", Cursor: cursor));
            Assert.True(page.Succeeded, page.Refusal?.Message);
            Assert.True(ReadBudget.EmittedBytes(page.Value!) <= ReadBudget.Bytes);
            Assert.Equal(Rows, page.Value!.Total);
            Assert.Equal(page.Value.Items.Count, page.Value.Limit);
            seen.AddRange(page.Value.Items.Select(item => item.Form));
            cursor = page.Value.NextCursor;
            pages++;
        }
        while (cursor is not null);

        Assert.True(pages > 1, "sixty dispositions with evidence must not fit one 8 KB page");
        Assert.Equal(forms.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(9, WordTypeDispositionCommands.List(new ListDispositionsRequest(_project, "1.0", Limit: 9)).Value!.Items.Count);
    }
}
