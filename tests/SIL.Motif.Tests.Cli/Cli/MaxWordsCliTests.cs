using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class MaxWordsCliTests
{
    [Theory]
    [InlineData("5", "5")]
    [InlineData("all", "all")]
    public void AssessCliParsesMaxWordsFlag(string raw, string expected)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        AssessRequest? captured = null;
        var exit = global::SIL.Motif.Cli.Program.Run(
            ["assess", "Sample.fwdata", "--max-words", raw],
            output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { },
            request =>
            {
                captured = request;
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal("stop", FailureReason.Refused, "stop"));
            });

        Assert.NotNull(captured);
        Assert.Equal(expected, captured!.MaxWords);
        Assert.NotEqual(0, exit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    public void AssessCliRejectsInvalidMaxWordsFlag(string raw)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var called = false;
        var exit = global::SIL.Motif.Cli.Program.Run(
            ["assess", "Sample.fwdata", "--max-words", raw],
            output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { },
            _ =>
            {
                called = true;
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal("stop", FailureReason.Refused, "stop"));
            });

        Assert.False(called);
        Assert.NotEqual(0, exit);
    }

    [Fact]
    public void AssessSummaryTextIncludesNotParsedCountAndLimitLine()
    {
        var page = new JsonObject
        {
            ["counts"] = JsonSerializer.SerializeToNode(new AssessmentCounts(5, 2, 0, 0, 0, 0, 2, 0, NotParsed: 3)),
            ["assessment"] = null,
            ["showing"] = "showing 1-2 of 5",
            ["parseLimit"] = new JsonObject
            {
                ["limit"] = "2",
                ["seed"] = 7,
                ["parsed"] = 2,
                ["notParsed"] = 3,
                ["total"] = 5,
                ["explicit"] = 0,
                ["limited"] = true,
                ["saved"] = false,
            },
            ["words"] = new JsonArray(),
        };

        var text = AssessmentTextRenderer.RenderAssessSummary(page, "p.fwdata", asJson: false).Output;
        Assert.Contains("; 3 not parsed", text, StringComparison.Ordinal);
        Assert.Contains("Max-words limit: 2 (seed 7); 2 parsed, 3 not parsed", text, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryWordsTextIncludesMaxWordsLineWhenLimited()
    {
        var answer = new JsonObject
        {
            ["subject"] = "words",
            ["at"] = "baseline",
            ["total"] = 10,
            ["maxWords"] = new JsonObject
            {
                ["limit"] = "4",
                ["seed"] = 11,
                ["parsed"] = 4,
                ["notParsed"] = 6,
                ["total"] = 10,
                ["explicit"] = 0,
                ["limited"] = true,
                ["saved"] = true,
            },
            ["rows"] = new JsonArray(),
        };

        var text = SubjectQueryCli.RenderText(answer, new Dictionary<string, string>(), ["words"]);
        Assert.Contains("# max-words: 4 (seed 11); 4 parsed, 6 not parsed of 10", text, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryWordsTextPutsThePartialMessageOnTheFirstLineAndShowsNoTotal()
    {
        const string Partial = "4 of 12 words parsed; no totals. For all: --max-words all";
        var answer = new JsonObject { ["partial"] = Partial, ["subject"] = "words", ["at"] = "baseline", ["rows"] = new JsonArray() };

        var text = SubjectQueryCli.RenderText(answer, new Dictionary<string, string>(), ["words"]);

        Assert.Equal(["# " + Partial, "# words at baseline"], text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    public void TrialCliRejectsInvalidMaxWordsFlag(string raw)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = global::SIL.Motif.Cli.Program.Run(
            ["trial", "--project", "Sample.fwdata", "proposal/abc", "--max-words", raw],
            output, error, new Dictionary<string, string?>(StringComparer.Ordinal), static (_, _) => { });

        Assert.NotEqual(0, exit);
    }
}
