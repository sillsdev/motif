using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The goldens under Golden/explain-parity were written by the verbs this one replaced
/// (<c>parse --trace --json</c> and <c>generate --batch</c>), run on this same project with the real parser.
/// </summary>
public sealed class ExplainParityTests : IDisposable
{
    private ConformanceProject? _project;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "motif-explain-parity-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _project?.Dispose();
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    [RealParserFact]
    public void ExplainWordPrintsWhatParseTraceJsonPrinted()
    {
        var (managed, fwdata, parser) = Prepare();
        Assert.Equal(Golden("parse-short.json"), Normalize(Run(managed, parser, "explain", "--word", _project!.OneAnalysisShort, "--project", fwdata,
            "--max-paths", "16", "--json", "--out", Path.Combine(Work(), "short.json"))));
        Assert.Equal(Golden("parse-long.json"), Normalize(Run(managed, parser, "explain", "--word", _project.OneAnalysisLong, "--project", fwdata,
            "--max-paths", "4", "--json", "--out", Path.Combine(Work(), "long.json"))));
    }

    [RealParserFact]
    public void ExplainBatchWritesTheRowsAndPrintsTheSummaryGenerateBatchDid()
    {
        var (managed, fwdata, parser) = Prepare();
        Directory.CreateDirectory(_work);
        var rows = Path.Combine(_work, "rows.jsonl");
        File.WriteAllText(rows,
            "{\"id\":\"r1\",\"entry\":\"0562019d-9f0a-469c-a232-fea24ee87a24\"}\n\n{\"id\":\"r2\",\"entry\":\"17a6f27a-158f-4eaa-80ab-84a96853eef0\"}\n" +
            "{\"id\":\"r3\",\"entry\":\"00000000-0000-0000-0000-000000000001\"}\n");
        var rowsOut = Path.Combine(_work, "rows-out.jsonl");

        var summary = Run(managed, parser, "explain", "--batch", rows, "--project", fwdata, "--out", rowsOut, "--json");

        var document = (JsonObject)JsonNode.Parse(Normalize(summary))!;
        AssertOnlyWaitNotices(document);
        document.Remove("notices");
        var golden = JsonNode.Parse(Golden("batch.sum.json"))!;
        Assert.True(JsonNode.DeepEquals(golden, document), document.ToJsonString());
        Assert.Equal(Golden("batch.rows.jsonl"), Normalize(File.ReadAllText(rowsOut)));
    }

    // A parser slot taken by a parallel test makes the call say it waited, which is not a difference in the answer.
    private static void AssertOnlyWaitNotices(JsonObject document)
    {
        if (document["notices"] is not JsonArray notices) return;
        var others = notices.Where(notice => notice?["kind"]?.GetValue<string>() != "wait").ToList();
        Assert.True(others.Count == 0, string.Join('\n', others.Select(notice => notice?.ToJsonString())));
    }

    private string Work() { Directory.CreateDirectory(_work); return _work; }

    private (string Managed, string Fwdata, string Parser) Prepare()
    {
        _project = new ConformanceProject();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_project.FwDataPath), _project.ManagedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return (_project.ManagedRoot, _project.FwDataPath, PanGlossExecutable.TryLocate()!);
    }

    private static string Run(string managed, string parser, params string[] args)
    {
        var result = CliInProcess.Run(managed, parser, false, args);
        Assert.True(result.ExitCode == 0, string.Join(' ', args) + "\n" + result.Output + result.Error);
        var outIndex = Array.IndexOf(args, "--out");
        var isBatch = Array.IndexOf(args, "--batch") >= 0;
        return outIndex >= 0 && !isBatch ? File.ReadAllText(args[outIndex + 1]) : result.Output;
    }

    private static string Normalize(string text)
    {
        text = text.ReplaceLineEndings("\n");
        text = Regex.Replace(text, "\"(parserVersion|parserBuild|panglossVersion)\":\\s*\"[^\"]*\"", "\"$1\": \"<parser>\"");
        text = Regex.Replace(text, "\"[0-9a-f]{40}:(snapshot-semantic-sha256-v1:)", "\"<parser-commit>:$1");
        return Regex.Replace(text, "\"out\":\\s*\"[^\"]*\"", "\"out\": \"<out>\"");
    }

    private static string Golden(string name) => File.ReadAllText(Path.Combine(GoldenRoot(), name)).ReplaceLineEndings("\n");

    private static string GoldenRoot() => Path.Combine(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..")), "tests", "SIL.Motif.Tests.Cli", "Golden", "explain-parity");
}
