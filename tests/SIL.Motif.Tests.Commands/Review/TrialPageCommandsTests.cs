using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Commands.Review.SyntheticTrialPublish;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Every command the Trial page can print exists and is open to the one it is printed for.</summary>
public sealed class TrialPageCommandsTests
{
    private static readonly string NoProject = MachineScope.UniqueScratch("motif-no-project-") + ".fwdata";

    [Fact]
    public async Task EveryPrintedCommandIsRealAndOpenToTheOneAsking()
    {
        var report = (await RunAsync(8, _ => [Reading(1, 1)], i => i < 2 ? [] : [Reading(2, 1)])).Report;
        var current = report with
        {
            Freshness = new Freshness(FreshnessRelation.Current, []), StoppedDeclarableWords = 1,
        };
        var alerts = new AlertRead(new ReadingAlertTable.Result(new ReadingAlerts(
            new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01),
            [new ReadingAlert("word7", "change", "group", ReadingAlertKinds.DisapprovedGained)]),
            new Dictionary<string, string>()), null);
        var held = current with
        {
            Gate = current.Gate! with
            {
                State = TrialGateState.Loss,
                Holds = [.. Enum.GetValues<TrialHoldKind>().Select(kind => new TrialHold(kind, 1, ["word0"], "Run it.", null))],
            },
        };
        var verdicts = typeof(RefusalCodes).GetFields().Select(field => (string)field.GetRawConstantValue()!)
            .Select(code => new ApplyVerdict.Answer(new Refusal(code, FailureReason.Refused, "Refused.")))
            .Concat([new(null), new(null, "not read")])
            .Concat(new[] { ManifestStatus.Rejected, ManifestStatus.Withdrawn, ManifestStatus.Superseded,
                ManifestStatus.Applied }.Select(status => new ApplyVerdict.Answer(null, null, status)))
            .ToArray();
        var wrong = new SortedSet<string>(StringComparer.Ordinal);
        var seen = 0;

        foreach (var asker in new[] { TestActors.Person, TestActors.Agent, TestActors.Mcp })
        foreach (var shown in new[] { report, current, held, current with { Gate = null } })
        foreach (var verdict in verdicts)
        {
            var page = TrialPage.Of(NoProject, new AvailableTrialResult(shown), alerts, verdict, asker, limit: 200)!;
            foreach (var answer in page["decisions"]!.AsArray().SelectMany(item => item!["answers"]!.AsArray()))
                Check(asker, (string)answer!["say"]!, (string)answer["command"]!);
            Check(asker, "", (string)page["fullReport"]!);
        }

        Assert.True(seen > 100, "the pages printed " + seen + " commands");
        Assert.Empty(wrong);

        void Check(Actor asker, string say, string command)
        {
            seen++;
            var words = command.Split(' ');
            var named = CommandCatalog.All.Where(item => words.Skip(1).Take(item.Name.Split(' ').Length)
                    .SequenceEqual(item.Name.Split(' ')))
                .MaxBy(item => item.Name.Length)!;
            // A hand-off is a command for the person, and says so.
            var runner = say.StartsWith("Ask the person", StringComparison.Ordinal) ? TestActors.Person : asker;
            if (words[0] != "motif" || named?.Cli?.Syntax is not { } syntax)
                wrong.Add("no such command: " + command);
            else if (words.Where(word => word.StartsWith("--", StringComparison.Ordinal))
                         .Any(word => !syntax.FlagNames.Contains(word[2..])))
                wrong.Add("no such option: " + command);
            else if (runner.McpCaller is not null ? !named.IsAgentTool
                         : !new CommandSurfacePolicy(false, runner.IsAgent).IsAvailable(named))
                wrong.Add("not open to " + runner.Identity + ": " + named.Name);
        }
    }
}
