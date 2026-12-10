using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The reads changed for #398 slice C, run as <c>--json</c> on the CLI: the bytes on stdout are within 8 KB on every page, and paging by
/// <c>nextCursor</c> visits every row exactly once over at least three pages.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GroupCCliSerializedOutputTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-group-c-cli-" + Guid.NewGuid().ToString("N"));

    private (int Bytes, JsonNode Answer) Run(params string[] arguments)
    {
        Directory.CreateDirectory(_root);
        var result = CliInProcess.Run(_root, null, false, arguments);
        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        return (Encoding.UTF8.GetByteCount(result.Output), JsonNode.Parse(result.Output)!);
    }

    private static string[] With(string[] arguments, string? cursor) => cursor is null ? arguments : [.. arguments, "--cursor", cursor];

    [Fact]
    public void TextsListPagesToEveryTextWithinTheBudget()
    {
        var (path, ids) = GroupCReadSeeds.TextProject(pristine, Path.Combine(_root, "managed"));
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Run(With(["texts", "list", "--project", path, "--json"], cursor)),
            "texts", row => row["id"]!.GetValue<string>(), ids, minimumPages: 3);
    }

    [Fact]
    public void JobsListPagesToEveryJobWithinTheBudget()
    {
        var (_, ids) = GroupCReadSeeds.JobProject(_root, _root);
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = Run(With(["jobs", "list", "--json"], cursor));
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            seen.AddRange(answer["jobs"]!.AsArray().Select(row => row!["jobId"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages >= 3, pages + " pages");
        Assert.Equal(ids.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void JobsListSkipsNoJobWhenARowLeavesTheQueueBetweenPages()
    {
        var (path, ids) = GroupCReadSeeds.JobProject(_root, _root);
        var first = Run("jobs", "list", "--json");
        var shown = first.Answer["jobs"]!.AsArray().Select(row => row!["jobId"]!.GetValue<string>()).ToList();
        GroupCReadSeeds.LeaveQueue(path, shown[0]);
        var seen = new List<string>(shown);
        var cursor = first.Answer["nextCursor"]?.GetValue<string>();
        Assert.NotNull(cursor);
        while (cursor is not null)
        {
            var (_, answer) = Run("jobs", "list", "--cursor", cursor, "--json");
            seen.AddRange(answer["jobs"]!.AsArray().Select(row => row!["jobId"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
        }
        Assert.Equal(ids.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void SelectionRegressionShowPagesToEveryWordWithinTheBudget()
    {
        var (path, words) = GroupCReadSeeds.RegressionProject(_root);
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Run(With(["selection", "regression", "show", "--project", path, "--json"], cursor)),
            "words", row => row["word"]!.GetValue<string>(), words, minimumPages: 3);
    }

    [Fact]
    public void SourceShowPagesToEveryDocumentAndSourceListToEverySourceWithinTheBudget()
    {
        var (path, documents, sources) = GroupCReadSeeds.SourceProject(pristine, Path.Combine(_root, "managed"));
        GroupBReadSeeds.WalkEveryRowOnce(cursor =>
        {
            var (bytes, answer) = Run(With(["source", "show", "--project", path, "NOTES", "--json"], cursor));
            return (bytes, new JsonObject { ["documents"] = answer["corpus"]!["documents"]!.DeepClone(), ["nextCursor"] = answer["nextCursor"]?.DeepClone() });
        }, "documents", row => row["documentId"]!.GetValue<string>(), documents, minimumPages: 3);
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Run(With(["source", "list", "--project", path, "--json"], cursor)),
            "sources", row => row["id"]!.GetValue<string>(), sources.Order(StringComparer.CurrentCultureIgnoreCase).ToArray(), minimumPages: 3);
    }

    [Fact]
    public void ActivityPagesToEveryListAndTableRowWithinTheBudget()
    {
        var log = GroupCReadSeeds.ActivityLog(_root);
        var seen = new List<string>();
        int? total = null;
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = Run(With(["activity", "--log", log, "--json"], cursor));
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            total ??= answer["rowTotal"]!.GetValue<int>();
            seen.AddRange(GroupCReadSeeds.ActivityRows(answer));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages >= 3, pages + " pages");
        Assert.Equal(total, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
