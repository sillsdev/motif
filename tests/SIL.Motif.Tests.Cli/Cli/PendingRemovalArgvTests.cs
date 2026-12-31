using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>What an Apply refusal over pending changes names is removed by the command it names.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class PendingRemovalArgvTests(PristineProjectFixture pristine) : GdrScriptsRoundTripBase(pristine)
{
    [Fact]
    public async Task TheCommandAnApplyRefusalNamesRemovesEveryKindOfPendingChangeWithoutAChangeId()
    {
        var path = Project();
        await StageAsync(path, "guide", "add", "--project", path, "--title", "Stems");
        await StageAsync(path, "guide", "add", "--project", path, "--title", "Verbs");
        ApplyPending(path);
        Guid senseId;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
            senseId = cache.ServiceLocator.GetInstance<ILexSenseRepository>().AllInstances().First().Guid;
        var sense = CanonicalId.FromGuid(senseId).Value;
        string[] msas;
        using (var cache = new FwDataProjectLoader().LoadCache(path))
            msas = cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>().AllInstances().Take(2)
                .Select(msa => CanonicalId.FromGuid(msa.Guid).Value).ToArray();

        var created = ProposalCommands.New(new NewDraftRequest(path, "1.0", "other", "Other changes"), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", "other", sense, "en", "new gloss"), TestActors.Person).Succeeded);
        DraftRationale.Author(path, "other", "Edit a gloss", "Clarify the intended lexical meaning.");
        var finalized = DraftRationale.Finalize(new FinalizeRequest(path, "1.0", "other"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(path, "1.0", finalized.Value!.ProposalId).Succeeded);
        var target = finalized.Value.ProposalId;

        var words = Path.Combine(_root, "words.txt");
        File.WriteAllText(words, "one two three\n");
        var edit = Path.Combine(_root, "edit.md");
        File.WriteAllText(edit, "### How it works\n\nA new paragraph.\n");

        var cases = new (string Says, Func<Task> Stage)[]
        {
            ("Guide edit to GDR-1", () => StageAsync(path, "guide", "edit", "--project", path, "GDR-1", "--from-file", edit)),
            ("Guide section 'Nouns'", () => StageAsync(path, "guide", "add", "--project", path, "--title", "Nouns")),
            ("Guide move of GDR-2", () => StageAsync(path, "guide", "move", "--project", path, "GDR-2", "--before", "GDR-1")),
            ("Guide pattern 'Ambiguity: ", () => StageAsync(path, "guide", "pattern", "add", "--project", path, "GDR-1", msas[0], msas[^1])),
            ("Source 'words'", () => StageAsync(path, "source", "add", "--project", path, "words", "--name", "Words",
                "--kind", "word-list", "--path", words)),
            ("lexical/", () =>
            {
                var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(path, "1.0", PendingChanges.DraftName, sense,
                    "en", "pending gloss"), TestActors.Person);
                Assert.True(added.Succeeded, added.Refusal?.Message);
                return Task.CompletedTask;
            }),
        };
        foreach (var (says, stage) in cases)
        {
            await stage();
            var refusal = Refused(path, target);
            Assert.True(refusal.Message.Contains(says, StringComparison.Ordinal), says + ": " + refusal.Message);
            await RunNamedRemovalAsync(path, refusal.Message);
        }

        // The runner's refusal of an old Draft names remove-operations for these three creates.
        foreach (var stage in new[]
        {
            cases[1].Stage, cases[4].Stage,
            () => StageAsync(path, "guide", "source", "add", "--project", path, "--kind", "grammar", "--title",
                "A Grammar", "--citation", "c"),
        })
        {
            await stage();
            await RunNamedRemovalAsync(path, "'remove-operations --project <fwdata> --draft pending-changes " +
                string.Join(' ', PendingOperationIds(path)) + "'");
            var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0"));
            Assert.True(pending.Succeeded, pending.Refusal?.Message);
            Assert.Empty(pending.Value!.Changes);
        }

        await cases[0].Stage();
        await RunNamedRemovalAsync(path, Refused(path, target).Message);
        var applied = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, target, null, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    private Refusal Refused(string path, string proposalId)
    {
        var outcome = PendingChangesWorkflow.Apply(new ApplyProposalRequest(path, proposalId, null, TestActors.Person));
        Assert.Equal(RefusalCodes.ApplyPendingChanges, outcome.Refusal?.Code);
        return outcome.Refusal!;
    }

    private async Task RunNamedRemovalAsync(string path, string message)
    {
        var commands = Regex.Matches(message, "'(remove-[^']+)'").Select(match => match.Groups[1].Value).ToArray();
        Assert.True(commands.Length > 0, message);
        foreach (var command in commands)
        {
            var arguments = command.Split(' ').Select(part => part == "<fwdata>" ? path : part).Append("--json").ToArray();
            var run = await CliInProcess.RunAsync(_root, null, true, arguments);
            Assert.True(run.ExitCode == 0, command + ": " + run.Error);
        }
        Assert.Empty(PendingOperationIds(path));
    }

    private static string[] PendingOperationIds(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var draft = new ProposalRepository(database).FindPendingChangesDraft();
        using var json = System.Text.Json.JsonDocument.Parse(draft!.ProposalJson!);
        return json.RootElement.GetProperty("operations").EnumerateArray()
            .Select(operation => operation.GetProperty("operationId").GetString()!).ToArray();
    }

    private async Task StageAsync(string path, params string[] arguments)
    {
        var run = await CliInProcess.RunAsync(_root, null, true, [.. arguments, "--json"]);
        Assert.True(run.ExitCode == 0, string.Join(' ', arguments) + ": " + run.Error + run.Output);
    }

    private void ApplyPending(string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_root));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                runnerLauncher: runner);
            Assert.True(applied.Succeeded, applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied, applied.Value.Summary);
        }
        finally { runner.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
    }
}
