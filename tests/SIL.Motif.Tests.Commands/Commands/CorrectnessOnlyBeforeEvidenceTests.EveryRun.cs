using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

// A word with a wordform and one without are measured by the Trial as separate After runs.
public sealed partial class CorrectnessOnlyBeforeEvidenceTests
{
    private const string ListedWord = "listed-word";
    private const string UnlistedWord = "unlisted-word";

    [Fact]
    public async Task ApplyBindsEveryAfterRunSoTheNextBeforeSideParsesNoWords()
    {
        var parser = NewParser();
        var (path, pending, _) = await RunTriedProposalAsync(ListedWord, parser, ["Coverage", "Correctness"],
            UnlistedWord);
        var runs = TrialRuns(path, pending);
        Assert.Equal(2, runs.Count);

        var evidence = await ApplyAsync(path, pending, parser);

        Assert.True(evidence.Bound, evidence.Reason);
        Assert.Null(evidence.Unbound);
        Assert.Equal(2, evidence.Words);
        var (reused, parsed) = AssessBeforeAgain(path, parser, evidence);
        Assert.Empty(parsed);
        Assert.Equal(new ParseReuseReport(2, 0, null), reused);
    }

    [Fact]
    public async Task ARunThatFailsItsCheckIsNamedAndTheOtherRunIsStillBound()
    {
        var parser = NewParser();
        var (path, pending, _) = await RunTriedProposalAsync(ListedWord, parser, ["Coverage", "Correctness"],
            UnlistedWord);
        var failing = TrialRuns(path, pending).Single(run => run.Selection.Words.Contains(ListedWord));
        using (var database = ProjectMotifDatabase.Open(path))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE AssessmentInvocations SET EvidenceJson = replace(EvidenceJson, $old, $new) " +
                "WHERE InvocationId = $id;";
            command.Parameters.AddWithValue("$old", failing.Invocation!.ApprovedExpectationsSha256!);
            command.Parameters.AddWithValue("$new", "sha256:" + new string('e', 64));
            command.Parameters.AddWithValue("$id", failing.Invocation.InvocationId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var evidence = await ApplyAsync(path, pending, parser);

        Assert.True(evidence.Bound, evidence.Reason);
        Assert.Equal(1, evidence.Words);
        var unbound = Assert.Single(evidence.Unbound!);
        Assert.Equal(failing.AssessmentId, unbound.AssessmentId);
        Assert.Contains("approved expectations differ", unbound.Reason, StringComparison.Ordinal);
        var (reused, parsed) = AssessBeforeAgain(path, parser, evidence);
        Assert.Equal([ListedWord], parsed);
        Assert.Equal(new ParseReuseReport(1, 1, null), reused);
    }

    private static List<AssessmentRecord> TrialRuns(string path, PendingChangesSnapshot pending)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return new AssessmentRepository(database).ListByProposal(CanonicalId.Parse(pending.DraftId!))
            .Where(record => record.Kind == AssessmentKinds.Correctness).ToList();
    }

    private static async Task<BeforeEvidenceReport> ApplyAsync(string path, PendingChangesSnapshot pending, string parser)
    {
        var applied = await Wait.Bound(Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, pending.DraftId!, pending.Revision, TestActors.Person), parserPath: parser)),
            "Apply to finish", StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        return applied.Value!.Receipt!.BeforeEvidence!;
    }

    private (ParseReuseReport? Reused, string[] Parsed) AssessBeforeAgain(
        string path, string parser, BeforeEvidenceReport evidence)
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        TrialLimits limits;
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var scope = ScopeCodec.ReadTrial(new AssessmentRepository(database).Get(evidence.AssessmentId!).ScopeJson, "test");
            limits = new TrialLimits(scope.PerWordLimit, scope.PerWordParserWorkLimit);
        }
        var wordsLog = Path.Combine(_root, "before-words.log");
        FakeParser.BehaveBesideExecutable(parser, new { batchWordsLogPath = wordsLog });
        var again = TrialBaselines.Assess(path, [ListedWord, UnlistedWord], RootFor(path), parser,
            CancellationToken.None, limits);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        var parsed = File.Exists(wordsLog)
            ? File.ReadAllLines(wordsLog).SelectMany(line => line.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToArray()
            : [];
        return (again.Value!.ParseReuse, parsed);
    }
}
