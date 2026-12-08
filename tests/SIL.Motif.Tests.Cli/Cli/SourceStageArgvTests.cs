using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>The Source verbs that stage into the pending changes, as the command line runs them.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SourceStageArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-source-stage-argv-" + Guid.NewGuid().ToString("N"));

    private string ProjectWithBaseline()
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root).Succeeded);
        return path;
    }

    private static int Invalid => FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument);

    [Fact]
    public async Task AddAndTheEditVerbsStageRowsInThePendingChangesAndWriteNothingToTheProject()
    {
        var path = ProjectWithBaseline();

        var add = await CliProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB",
            "--name", "World English Bible", "--versification", "English", "--context", "MAT-JHN", "--json");
        Assert.True(add.ExitCode == 0, add.Error);
        var staged = ProjectionJson.Deserialize<SourceStageResponse>(add.Output)!;
        Assert.Equal("WEB", staged.Source);
        Assert.Single(staged.Operations);

        foreach (var arguments in new[]
                 {
                     new[] { "set-name", "WEB", "WEB two" }, ["set-context", "WEB", "MAT-ACT"],
                     ["set-versification", "WEB", "Original"], ["remove", "WEB"], ["restore", "WEB"],
                 })
        {
            var run = await CliProcess.RunAsync(_root, null, true, ["source", arguments[0], "--project", path, .. arguments[1..]]);
            Assert.True(run.ExitCode == 0, arguments[0] + ": " + run.Error);
            Assert.Contains("Staged 1 change(s) for Source WEB", run.Output);
        }

        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!;
        Assert.Equal(["source-add", "source-set-name", "source-set-context", "source-set-versification", "source-restore"],
            pending.Changes.Select(change => change.Kind));
        var list = await CliProcess.RunAsync(_root, null, true, "source", "list", "--project", path, "--all", "--json");
        Assert.Empty(ProjectionJson.Deserialize<SourceListResponse>(list.Output)!.Sources);
    }

    [Fact]
    public async Task MissingFlagsAndArgumentsAreUsageErrorsAndABadValueIsRefusedByItsCode()
    {
        var path = ProjectWithBaseline();

        Assert.Equal(Invalid, (await CliProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB")).ExitCode);
        Assert.Equal(Invalid, (await CliProcess.RunAsync(_root, null, true, "source", "set-name", "--project", path, "WEB")).ExitCode);
        Assert.Equal(Invalid, (await CliProcess.RunAsync(_root, null, true, "source", "remove", "--project", path)).ExitCode);

        var badVersification = await CliProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB",
            "--name", "x", "--versification", "No such", "--context", "MAT", "--json");
        Assert.Equal(RefusalCodes.SourceVersificationUnknown, ProjectionJson.Deserialize<FailureEnvelope>(badVersification.Error)!.Code);
        var absentFolder = await CliProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "WEB",
            "--name", "x", "--versification", "English", "--context", "MAT", "--folder", Path.Combine(_root, "absent"), "--json");
        Assert.Equal(RefusalCodes.SourceFolderMissing, ProjectionJson.Deserialize<FailureEnvelope>(absentFolder.Error)!.Code);
    }

    [Fact]
    public async Task ApproveAndClearNeedTheirArgumentsAndAnUnknownSourceIsRefusedByItsCode()
    {
        var path = ProjectWithBaseline();

        Assert.Equal(Invalid, (await CliProcess.RunAsync(_root, null, true, "source", "approve", "--project", path, "WEB")).ExitCode);
        Assert.Equal(Invalid, (await CliProcess.RunAsync(_root, null, true, "source", "clear", "--project", path, "WEB")).ExitCode);
        var unknown = await CliProcess.RunAsync(_root, null, true, "source", "approve", "--project", path, "NOPE", "MAT 1:1#2",
            "--analysis", CanonicalId.Mint().Value, "--json");
        Assert.Equal(RefusalCodes.SourceNotFound, ProjectionJson.Deserialize<FailureEnvelope>(unknown.Error)!.Code);
        var cleared = await CliProcess.RunAsync(_root, null, true, "source", "clear", "--project", path, "NOPE", "MAT 1:1#2", "--json");
        Assert.Equal(RefusalCodes.SourceNotFound, ProjectionJson.Deserialize<FailureEnvelope>(cleared.Error)!.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public async Task ApplyIsABooleanFlagSoItDoesNotSwallowTheIdThatFollowsIt()
    {
        var path = ProjectWithBaseline();

        var run = await CliProcess.RunAsync(_root, null, true, "source", "remove", "--project", path, "--apply", "WEB",
            "--autonomous", "--json");

        Assert.Equal(RefusalCodes.ApplyMessageRequired, ProjectionJson.Deserialize<FailureEnvelope>(run.Error)!.Code);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    // Stages a Writing System add plus a new default, which loses words, so the autonomous gate stands on it.
    private static void StageGatedChangeInPendingChanges(string path)
    {
        ProjectStoreCommand.Run(path, "1.0", (database, _) =>
            CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database))));
        var composed = ProposalCommands.Compose(new(path, "1.0", PendingChanges.DraftName,
        [
            new("compose-add-vernacular-writing-system", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "add", null),
            new("compose-set-default-vernacular", JsonSerializer.SerializeToElement(new { ws = "ta-Latn" }), "default", null),
        ], null));
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
    }

    private string WordList(string name)
    {
        var file = Path.Combine(_root, name + ".txt");
        File.WriteAllText(file, "alpha\nbeta\n");
        return file;
    }

    [Fact]
    public async Task ARefusedApplyLeavesNothingStagedAndEarlierPendingChangesAlone()
    {
        var path = ProjectWithBaseline();
        StageGatedChangeInPendingChanges(path);
        var before = PendingChanges.MarkPending(path)!;
        Assert.NotNull(before.Json);

        var run = await CliProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "LIST",
            "--name", "Words", "--kind", "word-list", "--path", WordList("list"), "--apply", "--autonomous",
            "--message", "Register the word list", "--json");

        var refusal = ProjectionJson.Deserialize<FailureEnvelope>(run.Error)!;
        Assert.NotEqual(0, run.ExitCode);
        Assert.StartsWith("apply.", refusal.Code);
        Assert.Contains("Nothing was staged", refusal.Message);
        Assert.Equal(before.Json, PendingChanges.MarkPending(path)!.Json);
    }

    private static string[] StageOwnSource(string path, string root)
    {
        var folder = Path.Combine(root, "words.txt");
        File.WriteAllText(folder, "alpha\n");
        var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LIST", "Words", Kind: "word-list", Path: folder));
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        return [.. staged.Value!.Operations.Select(operation => operation.OperationId)];
    }

    [Fact]
    public void AnAgentRemovesOnlyChangesAnAgentStagedAndAPersonRemovesAny()
    {
        var path = ProjectWithBaseline();
        string Stage(string id, bool agent)
        {
            var folder = Path.Combine(_root, id + ".txt");
            File.WriteAllText(folder, "alpha\n");
            using var caller = agent ? CallerIdentity.EnterAutonomousCli() : null;
            var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, id, id, Kind: "word-list", Path: folder));
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            return PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes
                .Single(change => change.Word == id).ChangeId;
        }
        CommandOutcome<PendingChangesSnapshot> Remove(string changeId, bool agent)
        {
            using var caller = agent ? CallerIdentity.EnterAutonomousCli() : null;
            var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
            return PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, changeId));
        }

        var agentOne = Stage("AGENT1", true);
        var person = Stage("PERSON", false);
        var agentTwo = Stage("AGENT2", true);

        var refusedPerson = Remove(person, true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusedPerson.Refusal?.Code);
        Assert.Contains(person, refusedPerson.Refusal!.Message);
        Assert.Equal(person, refusedPerson.Refusal.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Equal(3, PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes.Count);

        var removedOwn = Remove(agentOne, true);
        Assert.True(removedOwn.Succeeded, removedOwn.Refusal?.Message);

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            foreach (var entry in stored["composerProvenance"]!.AsArray())
                if (entry!["changeId"]?.GetValue<string>() == agentTwo)
                {
                    entry.AsObject().Remove("stagedBy");
                    entry.AsObject().Remove("stagedByAgent");
                }
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }
        var refusedUnknown = Remove(agentTwo, true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusedUnknown.Refusal?.Code);
        Assert.Equal(agentTwo, refusedUnknown.Refusal!.Facts[RefusalFactNames.UnknownAuthorChangeIds]);
        Assert.Contains("No known author", refusedUnknown.Refusal.Message);

        Assert.True(Remove(person, false).Succeeded);
        var last = Remove(agentTwo, false);
        Assert.True(last.Succeeded, last.Refusal?.Message);
        Assert.Empty(last.Value!.Changes);
    }

    // Stages one word-list Source per id (as an agent or a person) and blanks the author of the ids named.
    private (string Path, Dictionary<string, string> Ids) StageForUnattributed(
        (string Id, bool Agent, bool Unattributed)[] changes)
    {
        var path = ProjectWithBaseline();
        var ids = new Dictionary<string, string>();
        foreach (var (id, agent, _) in changes)
        {
            var folder = Path.Combine(_root, id + ".txt");
            File.WriteAllText(folder, "alpha\n");
            using var caller = agent ? CallerIdentity.EnterAutonomousCli() : null;
            var staged = ProposalCommands.StageSourceAdd(new SourceAddRequest(path, id, id, Kind: "word-list", Path: folder));
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
            ids[id] = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes
                .Single(change => change.Word == id).ChangeId;
        }
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        foreach (var entry in stored["composerProvenance"]!.AsArray())
            foreach (var (id, _, unattributed) in changes)
                if (unattributed && entry!["changeId"]?.GetValue<string>() == ids[id])
                {
                    entry.AsObject().Remove("stagedBy");
                    entry.AsObject().Remove("stagedByAgent");
                }
        repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        return (path, ids);
    }

    private static CommandOutcome<PendingChangesSnapshot> RemoveAs(string path, string changeId, bool agent)
    {
        using var caller = agent ? CallerIdentity.EnterAutonomousCli() : null;
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
        return PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, changeId));
    }

    private static void SetMayRemoveUnattributed(string path, string text) =>
        File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"), text);

    [Fact]
    public void WithTheSettingOffAnAgentIsRefusedAnUnattributedChangeAndTheRefusalNamesTheSetting()
    {
        var (path, ids) = StageForUnattributed([("UNKNOWN", true, true)]);

        var refused = RemoveAs(path, ids["UNKNOWN"], agent: true);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(ids["UNKNOWN"], refused.Refusal!.Facts[RefusalFactNames.UnknownAuthorChangeIds]);
        Assert.Equal(RefusalFactNames.MayRemoveUnattributedSetting, refused.Refusal.Facts[RefusalFactNames.UnattributedSetting]);
        Assert.Contains("may-remove-unattributed", refused.Refusal.Message);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void WithTheSettingOnAnAgentRemovesAnUnattributedChangeAndTheSuccessNamesIt()
    {
        var (path, ids) = StageForUnattributed([("UNKNOWN", true, true)]);
        SetMayRemoveUnattributed(path, "[agents]\nmay-remove-unattributed = true\n");

        var removed = RemoveAs(path, ids["UNKNOWN"], agent: true);

        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Empty(removed.Value!.Changes);
        Assert.Equal([ids["UNKNOWN"]], removed.Value.RemovedUnattributedChangeIds);
        Assert.Contains("\"removedUnattributedChangeIds\"", ProjectionJson.Serialize(removed.Value));
    }

    [Fact]
    public async Task TheCliTextOfAnAgentsUnattributedRemovalNamesTheChangeAndConfigShowTextShowsTheSetting()
    {
        var (path, ids) = StageForUnattributed([("UNKNOWN", true, true)]);
        SetMayRemoveUnattributed(path, "[agents]\nmay-remove-unattributed = true\n");
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;

        var run = await CliProcess.RunAsync(_root, null, true, "remove-pending-change", "--project", path,
            "--expected-revision", revision, "--change-id", ids["UNKNOWN"], "--autonomous");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("may-remove-unattributed", run.Output);
        Assert.Contains(ids["UNKNOWN"], run.Output);

        var show = await CliProcess.RunAsync(_root, null, true, "config", "show", "--project", path);
        Assert.Contains("may-remove-unattributed", show.Output);
        Assert.Contains("on", show.Output.Split('\n').Single(line => line.Contains("may-remove-unattributed")));
    }

    [Fact]
    public void WithTheSettingOnAnAgentIsStillRefusedAPersonsChangeAndTheRefusalDoesNotOfferTheSetting()
    {
        var (path, ids) = StageForUnattributed([("PERSON", false, false)]);
        SetMayRemoveUnattributed(path, "[agents]\nmay-remove-unattributed = true\n");

        var refused = RemoveAs(path, ids["PERSON"], agent: true);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(ids["PERSON"], refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.False(refused.Refusal.Facts.ContainsKey(RefusalFactNames.UnattributedSetting));
        Assert.DoesNotContain("may-remove-unattributed", refused.Refusal.Message);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void WithTheSettingOnAnAgentRemovesAnAgentsChangeAndOnlyAnUnattributedOneIsNamed()
    {
        var (path, ids) = StageForUnattributed([("OWN", true, false), ("UNKNOWN", true, true), ("PERSON", false, false)]);
        SetMayRemoveUnattributed(path, "[agents]\nmay-remove-unattributed = true\n");

        var own = RemoveAs(path, ids["OWN"], agent: true);
        Assert.True(own.Succeeded, own.Refusal?.Message);
        Assert.Null(own.Value!.RemovedUnattributedChangeIds);

        var unknown = RemoveAs(path, ids["UNKNOWN"], agent: true);
        Assert.True(unknown.Succeeded, unknown.Refusal?.Message);
        Assert.Equal([ids["UNKNOWN"]], unknown.Value!.RemovedUnattributedChangeIds);

        var person = RemoveAs(path, ids["PERSON"], agent: true);
        Assert.Equal(RefusalCodes.AgentHumanOnly, person.Refusal?.Code);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    [Fact]
    public void AnAgentWithAMalformedConfigIsRefusedAnUnattributedChangeAsConfigInvalidAndAPersonIsNot()
    {
        var (path, ids) = StageForUnattributed([("UNKNOWN", true, true)]);
        SetMayRemoveUnattributed(path, "[agents]\nmay-remove-unattributed = maybe\n");

        Assert.Equal("config.invalid", RemoveAs(path, ids["UNKNOWN"], agent: true).Refusal?.Code);
        Assert.True(RemoveAs(path, ids["UNKNOWN"], agent: false).Succeeded);
    }

    [Fact]
    public void EverySourceStagingRouteStampsAnMcpCallerAndItRemovesItsOwnButNotAPersons()
    {
        var path = ProjectWithBaseline();
        var mcp = CallerIdentity.McpPrefix + "lane/agent/session";
        void AsMcp(Func<CommandOutcome<SourceStageResponse>> stage)
        {
            using var caller = CallerIdentity.Enter(mcp);
            var staged = stage();
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        }
        AsMcp(() => ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LIST", "Words", "English", "MAT-JHN")));
        AsMcp(() => ProposalCommands.StageSourceRemove(new SourceRemoveRequest(path, "LIST")));
        AsMcp(() => ProposalCommands.StageSourceRestore(new SourceRestoreRequest(path, "LIST")));
        AsMcp(() => ProposalCommands.StageSourceSetName(new SourceSetNameRequest(path, "LIST", "Words two")));
        AsMcp(() => ProposalCommands.StageSourceSetContext(new SourceSetContextRequest(path, "LIST", "MAT-ACT")));
        AsMcp(() => ProposalCommands.StageSourceSetVersification(new SourceSetVersificationRequest(path, "LIST", "Original")));

        using (var database = ProjectMotifDatabase.Open(path))
        {
            var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            var rows = stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null).ToArray();
            Assert.NotEmpty(rows);
            Assert.All(rows, entry => Assert.True(entry!["stagedByAgent"]!.GetValue<bool>()));
        }
        var changes = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes;
        using var caller = CallerIdentity.Enter(mcp);
        var revision = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Revision;
        var removed = PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", revision, changes[0].ChangeId));
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
    }

    [Fact]
    public void AnMcpCallerIsRefusedAPersonsSourceChangeWithAMessageItCanActOn()
    {
        var path = ProjectWithBaseline();
        var folder = Path.Combine(_root, "words.txt");
        File.WriteAllText(folder, "alpha\n");
        Assert.True(ProposalCommands.StageSourceAdd(new SourceAddRequest(path, "LIST", "Words", Kind: "word-list", Path: folder)).Succeeded);
        var pending = PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!;
        using var caller = CallerIdentity.Enter(CallerIdentity.McpPrefix + "lane/agent/session");

        var refused = PendingChanges.Remove(new RemovePendingChangeRequest(path, "1.0", pending.Revision,
            pending.Changes[0].ChangeId));

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(pending.Changes[0].ChangeId, refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.EndsWith("Ask the person to remove it.", refused.Refusal.Message);
        Assert.DoesNotContain("--autonomous", refused.Refusal.Message);
        Assert.Equal(NextStep.AskPerson, RefusalCatalog.Specs[RefusalCodes.AgentHumanOnly].Next?.Command);
    }

    [Fact]
    public void UndoTakesBackOnlyTheCallsOwnOperations()
    {
        var path = ProjectWithBaseline();
        StageGatedChangeInPendingChanges(path);
        var before = PendingChanges.MarkPending(path);
        var own = StageOwnSource(path, _root);
        var after = PendingChanges.MarkPending(path);

        Assert.Equal(PendingChanges.StagingUndo.Undone, PendingChanges.UndoStaging(path, before, after, own));
        Assert.Equal(before!.Json, PendingChanges.MarkPending(path)!.Json);
    }

    [Fact]
    public void UndoLeavesTheDraftAloneWhenSomeoneElseStagedBetweenTheReads()
    {
        var path = ProjectWithBaseline();
        var before = PendingChanges.MarkPending(path);
        StageGatedChangeInPendingChanges(path); // another writer, after the before read and before the after read
        var own = StageOwnSource(path, _root);
        var after = PendingChanges.MarkPending(path);

        Assert.Equal(PendingChanges.StagingUndo.Left, PendingChanges.UndoStaging(path, before, after, own));
        Assert.Equal(after!.Json, PendingChanges.MarkPending(path)!.Json);
    }

    [Fact]
    public void UndoSaysUnknownWhenAMarkCouldNotBeReadAndNothingStagedWhenTheStageChangedNothing()
    {
        var path = ProjectWithBaseline();
        var mark = PendingChanges.MarkPending(path);

        Assert.Equal(PendingChanges.StagingUndo.Unknown, PendingChanges.UndoStaging(path, null, mark, ["x"]));
        Assert.Equal(PendingChanges.StagingUndo.Unknown, PendingChanges.UndoStaging(path, mark, null, ["x"]));
        Assert.Equal(PendingChanges.StagingUndo.NothingStaged, PendingChanges.UndoStaging(path, mark, mark, []));
    }

    [Fact]
    public async Task AnAutonomousSourceRegistrationAppliesWithoutATrial()
    {
        var path = ProjectWithBaseline();

        var run = await CliProcess.RunAsync(_root, null, true, "source", "add", "--project", path, "LIST",
            "--name", "Words", "--kind", "word-list", "--path", WordList("list"), "--apply", "--autonomous",
            "--message", "Register the word list", "--json");

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(path, "1.0")).Value!.Changes);
    }

    public void Dispose()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
                return;
            }
            // A CLI child or pooled connection can still add an entry while the delete enumerates.
            catch (IOException) when (attempt < 5) { Thread.Sleep(100 * attempt); }
        }
    }
}
