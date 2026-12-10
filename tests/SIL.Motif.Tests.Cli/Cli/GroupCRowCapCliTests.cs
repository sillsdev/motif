using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Reads whose single row is larger than the 8 KB budget (#1515), run as <c>--json</c> on the CLI: every page is still within 8 KB, each row
/// is visited once, and what was cut from the oversized row is counted in <c>notShown</c>.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GroupCRowCapCliTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-row-cap-cli-" + Guid.NewGuid().ToString("N"));

    private (int Bytes, JsonNode Answer) Run(params string[] arguments)
    {
        Directory.CreateDirectory(_root);
        var result = CliInProcess.Run(_root, null, false, arguments);
        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        return (Encoding.UTF8.GetByteCount(result.Output), JsonNode.Parse(result.Output)!);
    }

    private static string[] With(string[] arguments, string? cursor) => cursor is null ? arguments : [.. arguments, "--cursor", cursor];

    private static (List<JsonNode> Rows, List<JsonNode> Answers) Walk(Func<string?, (int Bytes, JsonNode Answer)> read, params string[] rowKeys)
    {
        var rows = new List<JsonNode>();
        var answers = new List<JsonNode>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = read(cursor);
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            foreach (var key in rowKeys)
                if (answer[key] is JsonArray array) rows.AddRange(array.Select(row => row!.DeepClone()));
            answers.Add(answer);
            cursor = answer["nextCursor"]?.GetValue<string>();
            Assert.True(++pages < 50, "paging does not end");
        }
        while (cursor is not null);
        return (rows, answers);
    }

    [Fact]
    public void SourceShowCutsTheTitleOfOneHugeDocumentToFitThePage()
    {
        var (path, documents) = GroupCReadSeeds.HugeRowSourceProject(pristine, Path.Combine(_root, "managed"));
        var (rows, answers) = Walk(cursor => Run(With(["source", "show", "--project", path, "NOTES", "--json"], cursor)));
        var ids = answers.SelectMany(answer => answer["corpus"]!["documents"]!.AsArray()).Select(row => row!["documentId"]!.GetValue<string>());
        Assert.Equal(documents, ids);
        Assert.Contains(answers, answer => answer["notShown"]?["documentTitle"] is not null);
        Assert.Empty(rows);
    }

    [Fact]
    public void SourceListCutsTheLongPathAndFilterOfOneHugeSourceAndNamesTheReadThatShowsItWhole()
    {
        var path = GroupCReadSeeds.HugePathSourceProject(pristine, Path.Combine(_root, "managed"));
        var (rows, answers) = Walk(cursor => Run(With(["source", "list", "--project", path, "--json"], cursor)), "sources");
        Assert.Equal(["BIG", "SMALL"], rows.Select(row => row["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        var cut = Assert.Single(answers, answer => answer["notShown"] is not null);
        Assert.True(cut["notShown"]!["path"]!.GetValue<int>() > 0);
        Assert.True(cut["notShown"]!["filter"]!.GetValue<int>() > 0);
        Assert.Contains("--limit 1", cut["nextStep"]!.GetValue<string>());
        var whole = Run("source", "list", "--project", path, "--limit", "1", "--json").Answer;
        Assert.Null(whole["notShown"]);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (IOException) { }
    }
}
