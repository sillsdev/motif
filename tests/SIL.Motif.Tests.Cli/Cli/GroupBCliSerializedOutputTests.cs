using SIL.Motif.Host;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Scripture.Fixtures;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The reads changed for #398 slice B, run as <c>--json</c> on the CLI: the bytes on stdout are within 8 KB on every page, and paging by
/// <c>nextCursor</c> visits every row exactly once.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GroupBCliSerializedOutputTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-group-b-cli-" + Guid.NewGuid().ToString("N"));

    private (int Bytes, JsonNode Answer) Run(params string[] arguments)
    {
        Directory.CreateDirectory(_root);
        var result = CliInProcess.Run(_root, null, false, arguments);
        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        return (Encoding.UTF8.GetByteCount(result.Output), JsonNode.Parse(result.Output)!);
    }

    private static string[] With(string[] arguments, string? cursor) => cursor is null ? arguments : [.. arguments, "--cursor", cursor];

    [Fact]
    public void ProgressTextsPassagesPageToEveryTextWithinTheBudget()
    {
        var (path, ids) = GroupBReadSeeds.ProgressTexts(pristine);
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var (bytes, answer) = Run(With(["progress", "--project", path, "--texts", string.Join(',', ids), "--detail", "passages", "--json"], cursor));
            Assert.True(bytes <= 8192, "page " + pages + " is " + bytes + " bytes");
            seen.AddRange(answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1);
        Assert.Equal(ids.Select(id => id.ToString()).Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void SourcePassageAndSourceProgressPageToEveryRowWithinTheBudget()
    {
        var path = GroupBReadSeeds.SourceProject(_root);
        GroupBReadSeeds.WalkEveryRowOnce(cursor => Run(With(["source", "passage", "--project", path, "--source", "WEB", "--ref", "MAT 1", "--json"], cursor)),
            "places", row => row["anchor"]!.GetValue<string>(), Enumerable.Range(1, GroupBReadSeeds.Places).Select(i => "MAT 1:1#" + i).ToArray());
        var seen = new List<string>();
        string? next = null;
        do
        {
            var (bytes, answer) = Run(With(["progress", "--project", path, "--source", "WEB", "--detail", "passages", "--json"], next));
            Assert.True(bytes <= 8192);
            seen.AddRange(answer["passages"]!.AsArray().Select(row => row!["id"]!.GetValue<string>()));
            next = answer["nextCursor"]?.GetValue<string>();
        }
        while (next is not null);
        Assert.Equal(GroupBReadSeeds.Passages, seen.Distinct().Count());
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public void PhonologyExamplesListShowAndResultsPageToEveryRowWithinTheBudget()
    {
        var seeds = GroupBReadSeeds.Phonology(pristine);
        var listed = new List<string>();
        string? cursor = null;
        do
        {
            var (bytes, answer) = Run(With(["phonology-examples", "list", "--project", seeds.Path, "--json"], cursor));
            Assert.True(bytes <= 8192);
            listed.AddRange(answer["items"]!.AsArray().Select(item => item!["revision"]!["setId"]!.GetValue<string>()));
            cursor = answer["nextCursor"]?.GetValue<string>();
        }
        while (cursor is not null);
        Assert.Equal(seeds.SetIds.Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));
        Assert.Equal(listed.Count, listed.Distinct().Count());

        GroupBReadSeeds.WalkEveryRowOnce(next => Run(With(["phonology-examples", "show", "--project", seeds.Path, seeds.RevisionId, "--json"], next)),
            "items", row => row["id"]!.GetValue<string>(), seeds.ExampleIds);
        GroupBReadSeeds.WalkEveryRowOnce(next => Run(With(["phonology-examples", "results", "--project", seeds.Path, seeds.AssessmentId, "--json"], next)),
            "items", row => row["example"]!["id"]!.GetValue<string>(), seeds.ExampleIds);
    }

    [Fact]
    public void AssessSummaryWithNoLimitPagesToEveryWordWithinTheBudget()
    {
        var response = new AssessCommandResponse(null!, null!, ["a-1"], "")
        {
            Words = Enumerable.Range(0, 1000).Select(index => new AssessmentWordResult("w" + index.ToString("D4"), "no-analysis", false,
                "Search completed", 1, null)).ToArray(),
            Measurements = [new ProducedAssessmentReference("a-1", "ParseTime", "inv")],
        };
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            string[] arguments = ["assess", Path.Combine(_root, "absent.fwdata"), "--summary", "--json"];
            var code = global::SIL.Motif.Cli.Program.Run(cursor is null ? arguments : [.. arguments, "--cursor", cursor], output, error,
                new Dictionary<string, string?>(StringComparer.Ordinal) { [MotifSettings.WorkerRoot] = _root }, static (_, _) => { },
                _ => CommandOutcome<AssessCommandResponse>.Success(response));
            Assert.True(code == 0, error.ToString() + output);
            Assert.True(Encoding.UTF8.GetByteCount(output.ToString()) <= 8192, "page " + pages + " is over 8 KB");
            var page = JsonNode.Parse(output.ToString())!;
            seen.AddRange(page["words"]!.AsArray().Select(word => word!["word"]!.GetValue<string>()));
            cursor = page["nextCursor"]?.GetValue<string>();
            pages++;
        }
        while (cursor is not null);
        Assert.True(pages > 1);
        Assert.Equal(Enumerable.Range(0, 1000).Select(index => "w" + index.ToString("D4")), seen);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
