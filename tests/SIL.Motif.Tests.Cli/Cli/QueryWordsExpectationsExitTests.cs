using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class QueryWordsExpectationsExitTests
{
    private static CommandOutcome<JsonObject> Answer(bool? met)
    {
        var answer = new JsonObject { ["subject"] = "words", ["at"] = "baseline", ["total"] = 1, ["rows"] = new JsonArray(new JsonObject { ["form"] = "lose", ["tokens"] = 1 }) };
        if (met is { } value)
            answer["expectations"] = new JsonObject
            {
                ["met"] = value, ["undeclared"] = value ? 0 : 1,
                ["lost"] = new JsonObject { ["words"] = 1 }, ["changed"] = new JsonObject { ["words"] = 0 }, ["doubled"] = new JsonObject { ["words"] = 0 },
                ["undeclaredWords"] = new JsonArray(value ? [] : [new JsonObject { ["form"] = "lose", ["tokens"] = 1, ["changeKind"] = "lost" }]),
            };
        return CommandOutcome<JsonObject>.Success(answer);
    }

    private static readonly Dictionary<string, string> NoFlags = [];

    [Theory]
    [InlineData(false, false, 6)]
    [InlineData(false, true, 6)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(null, false, 0)]
    public void AnUndeclaredChangeExitsWithTheTrialLossCodeAndEveryWordIsStillPrinted(bool? met, bool json, int exit)
    {
        var result = global::SIL.Motif.Cli.SubjectQueryCli.Finish(Answer(met), json, NoFlags, ["words"]);
        Assert.Equal(exit, result.ExitCode);
        Assert.Contains("lose", result.Output);
        if (met == false && !json) Assert.Contains("# undeclared lost: lose (1 tokens)", result.Output);
    }
}
