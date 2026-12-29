using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheTestCollection.Name)]
public sealed class IssueBatchTests : IDisposable
{
    private const string V = "1.0";
    private static readonly Actor Agent = TestActors.McpAs("tam/agent/s1");
    private readonly string _root = MachineScope.UniqueScratch("motif-issue-batch-");

    public IssueBatchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string NewProject()
    {
        using (var cache = NewLangProjFixture.CreateCache(_root))
        {
            MotifIssueSchema.Create(cache);
            new FwDataProjectLoader().Save(cache);
        }
        return NewLangProjFixture.FwDataPath(_root);
    }

    private static CommandOutcome<IssueBatchResponse> Run(string project, Actor actor, string lines,
        string? interpretation = null, bool dryRun = false) =>
        IssueCommands.Batch(new BatchIssueRequest(project, V, IssueCommands.ReadChanges(lines), interpretation, DryRun: dryRun), actor);

    private static IssueBatchResponse Ok(CommandOutcome<IssueBatchResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static IssueView Show(string project, string id) =>
        IssueCommands.Show(new ShowIssueRequest(project, V, id)).Value!.Item;

    private static int Count(string project) =>
        IssueCommands.List(new ListIssuesRequest(project, V, Limit: 200)).Value!.Total;

    [Fact]
    public void ThreeHundredChangesLoadAndSaveTheProjectOnce()
    {
        var project = NewProject();
        var lines = new List<string>
        {
            """{"verb":"add","title":"The epic","ref":"epic"}""",
            """{"verb":"add","title":"Kept number","number":900}""",
        };
        for (var index = 0; index < 149; index++)
        {
            lines.Add($$"""{"verb":"add","title":"Item {{index}}","parent":"@epic","ref":"i{{index}}","label":["area:noun"]}""");
            lines.Add($$"""{"verb":"comment","issue":"@i{{index}}","text":"Note {{index}}"}""");
        }

        using var tally = CostTally.Start();
        var done = Ok(Run(project, TestActors.Person, string.Join("\n", lines) + "\n"));

        Assert.Equal((1, 1), (tally.ProjectLoads, tally.ProjectSaves));
        Assert.Equal(300, done.Lines.Count);
        Assert.Equal(new IssueBatchLine(1, "add", "BI-1", "epic", "Added BI-1."), done.Lines[0]);
        Assert.Equal("BI-900", done.Lines[1].Issue);
        Assert.Equal(done.Lines[2].Issue, done.Lines[3].Issue);
        Assert.Equal(149, Show(project, "BI-1").Children.Count);
    }

    [Fact]
    public void EachVerbWorksOnAnIssueAnEarlierLineAdded()
    {
        var project = NewProject();

        Ok(Run(project, TestActors.Person, """
            {"verb":"add","title":"Blocker","number":7}
            {"verb":"add","title":"Work","ref":"w"}
            {"verb":"edit","issue":"@w","title":"Work, renamed","rung":2}
            {"verb":"label-add","issue":"@w","label":"area:noun,area:verb"}
            {"verb":"label-remove","issue":"@w","label":["area:verb"]}
            {"verb":"link","issue":"@w","blocked-by":"BI-7"}
            {"verb":"link","issue":"@w","needs-decision":"linguist","ask":"Which slot?"}
            {"verb":"unlink","issue":"@w","needs-decision":true,"answer":"The first."}
            {"verb":"unlink","issue":"@w","blocked-by":"BI-7"}
            {"verb":"close","issue":"BI-7","drop":"Replaced.","superseded-by":"@w"}
            """));

        var work = Show(project, "BI-8");
        Assert.Equal("Work, renamed", work.Title);
        Assert.Equal(["area:noun"], work.Labels);
        Assert.False(work.Blocked);
        Assert.Equal("BI-8", Show(project, "BI-7").SupersededBy);
    }

    [Fact]
    public void ARefusedLineWritesNothingAndEveryRefusedLineIsNamed()
    {
        var project = NewProject();
        Assert.True(IssueCommands.Add(new AddIssueRequest(project, V, "A person's"), TestActors.Person).Succeeded);
        var before = File.ReadAllBytes(project);

        var refused = Run(project, Agent, """
            {"verb":"add","title":"Fine","ref":"a"}
            {"verb":"edit","issue":"BI-1","title":"Not mine"}

            {"verb":"add","ref":"b"}
            {"verb":"comment","issue":"@b","text":"On the refused one"}
            {"verb":"edit","issue":"@a","titel":"Misspelt"}
            {"verb":"close","issue":"BI-99","done":true}
            not json
            {"verb":"comment","issue":"@a","text":"Fine too"}
            """, interpretation: "Filed the plan.");

        Assert.Equal(RefusalCodes.IssueBatchRefused, refused.Refusal!.Code);
        Assert.Equal("2,4,5,6,7,8", refused.Refusal.Facts["lines"]);
        var message = refused.Refusal.Message;
        Assert.Contains("6 of the 8 changes were refused", message, StringComparison.Ordinal);
        Assert.Contains("line 2, edit BI-1: BI-1 was filed by", message, StringComparison.Ordinal);
        Assert.Contains("[issue.not-yours]", message, StringComparison.Ordinal);
        Assert.Contains("An issue needs a title.", message, StringComparison.Ordinal);
        Assert.Contains("which line 4 did not add", message, StringComparison.Ordinal);
        Assert.Contains("'titel' is not an option of issue edit", message, StringComparison.Ordinal);
        Assert.Contains("[issue.not-found]", message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(project));
    }

    [Fact]
    public void ADryRunChecksEveryLineAndSavesNothing()
    {
        var project = NewProject();
        var before = File.ReadAllBytes(project);

        using var tally = CostTally.Start();
        var done = Ok(Run(project, TestActors.Person, """
            {"verb":"add","title":"First","ref":"a"}
            {"verb":"add","title":"Second","parent":"@a"}
            """, dryRun: true));

        Assert.True(done.DryRun);
        Assert.Equal(["BI-1", "BI-2"], done.Lines.Select(line => line.Issue));
        Assert.Equal(0, tally.ProjectSaves);
        Assert.Equal(before, File.ReadAllBytes(project));
        Assert.Equal(0, Count(project));
    }

    [Fact]
    public void ALinesOwnInterpretationWinsOverTheFiles()
    {
        var project = NewProject();

        Assert.Equal(RefusalCodes.IssueBatchRefused,
            Run(project, Agent, """{"verb":"add","title":"No interpretation"}""").Refusal!.Code);
        Ok(Run(project, Agent, """
            {"verb":"add","title":"Shared"}
            {"verb":"add","title":"Own","interpretation":"This line's own."}
            """, interpretation: "The whole file's."));

        Assert.Contains("The whole file's.", Assert.Single(Show(project, "BI-1").Comments), StringComparison.Ordinal);
        Assert.Contains("This line's own.", Assert.Single(Show(project, "BI-2").Comments), StringComparison.Ordinal);
    }
}
