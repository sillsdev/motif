using SIL.LCModel;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// <c>ApplyVerdict</c> calls Apply's checks in an order written a second time, so each row asks it and then runs the
/// real <c>apply</c> on the same project.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyVerdictAgreesWithApplyTests(PristineProjectFixture pristine) : ApplyAdmissionScenarios(pristine)
{
    // The first refusal of Apply for each state and asker; null where it goes through.
    private static readonly (string State, bool Agent, string? Code)[] Rows =
    [
        ("green", false, null),
        ("green", true, null),
        ("never-tried", false, "apply.trial-missing"),
        ("never-tried", true, "apply.trial-missing"),
        ("old-baseline", false, "apply.trial-stale"),
        ("old-baseline", true, "apply.trial-stale"),
        ("old-revision", false, "apply.trial-stale"),
        ("old-revision", true, "apply.trial-stale"),
        ("loss", false, "apply.trial-gate"),
        ("loss", true, "apply.trial-gate"),
        ("unmeasured", false, "apply.trial-gate"),
        ("unmeasured", true, "apply.trial-gate"),
        ("declined", false, "proposal.invalid-status"),
        ("declined", true, "proposal.invalid-status"),
        ("pending-changes", false, "apply.pending-changes"),
        ("pending-changes", true, "apply.pending-changes"),
        ("person-approvals", false, null),
        ("person-approvals", true, "apply.person-approvals-need-person"),
        ("text-delete-person", false, "apply.trial-missing"),
        ("text-delete-person", true, "apply.text-delete-needs-person"),
        ("loss+pending", false, "apply.pending-changes"),
        ("loss+pending", true, "apply.pending-changes"),
        ("other-build+loss", false, "apply.trial-build-differs"),
        ("other-build+loss", true, "apply.trial-gate"),
        ("never-tried+declined", false, "apply.trial-missing"),
        ("never-tried+declined", true, "apply.trial-missing"),
        ("loss+declined", false, "proposal.invalid-status"),
        ("loss+declined", true, "proposal.invalid-status"),
        ("person-approvals+loss", false, "apply.trial-gate"),
        ("person-approvals+loss", true, "apply.person-approvals-need-person"),
        ("pending-changes+declined", false, "apply.pending-changes"),
        ("pending-changes+declined", true, "apply.pending-changes"),
        ("working-set", false, null),
        ("failed-latest", false, "apply.trial-missing"),
        ("running-latest", false, "apply.trial-missing"),
        ("other-build", false, "apply.trial-build-differs"),
        ("no-build", false, "apply.trial-build-differs"),
        ("applied", false, null),
        ("marker", false, "apply.reconciliation-needed"),
        ("text-selected", false, "text.delete-in-selection"),
        ("other-build+pending", false, "apply.pending-changes"),
        ("applied+marker", false, null),
        ("uncited", true, "apply.agent-changes-uncited"),
        ("missing-guide", true, "apply.guide-section-missing"),
        ("working-set", true, null),
        ("failed-latest", true, "apply.trial-missing"),
        ("running-latest", true, "apply.trial-missing"),
        ("uncited+pending", true, "apply.pending-changes"),
        ("green+marker", true, "apply.reconciliation-needed"),
        ("no-evidence", false, "apply.not-ready"),
        ("no-evidence", true, "apply.not-ready"),
        ("gate-undeclared", true, "apply.gate-undeclared"),
        ("gate-undeclared", false, null),
        ("restored", false, "apply.applied-not-in-project"),
        ("restored", true, "apply.applied-not-in-project"),
        ("sense-gone", false, "apply.trial-gate"),
        ("sense-gone", true, "apply.trial-gate"),
        ("draft", false, "draft.invalid"),
        ("draft", true, "draft.invalid"),
        ("draft-with-rationale", false, "apply.dry-run-missing"),
        ("draft-with-rationale", true, "apply.dry-run-missing"),
    ];

    // Refusals of apply no row can ask for, each with why.
    private static readonly Dictionary<string, string> NotAsked = new[]
    {
        (Why: "Apply gives it only while it runs; the page says Apply checks again",
            Codes: new[] { RefusalCodes.ApplyAppliedContentMismatch, RefusalCodes.ApplyChangeUncertain, RefusalCodes.ApplyChangesChanged, RefusalCodes.ApplyDrift, RefusalCodes.ApplyDanglingLinks, RefusalCodes.ApplyStaleLinks, RefusalCodes.ApplyInProgress, RefusalCodes.ApplyNotSaved, RefusalCodes.ApplyNoteUnavailable, RefusalCodes.ApplyPreconditionFailed, RefusalCodes.ApplyProjectInUse, RefusalCodes.ApplyReopenFailed }),
        (Why: "It is about what the caller of apply types",
            Codes: new[] { RefusalCodes.ApplyAutonomousForce, RefusalCodes.ApplyMessageInvalid, RefusalCodes.ApplyMessageRequired }),
        (Why: "Only the one shared call that weighs the evidence gives it, so no order of it is written twice",
            Codes: new[] { RefusalCodes.ApplyDroppedGrammar, RefusalCodes.ApplyOrphanedAnswerOperations, RefusalCodes.ApplyPendingCorrections, RefusalCodes.ApplyRegression, RefusalCodes.ApplyTrialLimited, RefusalCodes.ApplyUnmeasuredWords }),
        (Why: "The shared fit check gives it; no state built here passes the checks before it",
            Codes: new[] { RefusalCodes.ApplyChangeNoLongerFits }),
    }.SelectMany(group => group.Codes, (group, code) => (code, group.Why))
        .ToDictionary(pair => pair.code, pair => pair.Why, StringComparer.Ordinal);

    public static TheoryData<string, bool> States()
    {
        var data = new TheoryData<string, bool>();
        foreach (var row in Rows) data.Add(row.State, row.Agent);
        return data;
    }

    [Theory]
    [MemberData(nameof(States))]
    public void TheAnswerIsTheOneApplyThenGives(string state, bool agent)
    {
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        var actor = agent ? TestActors.Mcp : TestActors.Person;
        var proposalId = Arrange(state);
        var expected = Rows.Single(row => row.State == state && row.Agent == agent).Code;
        var files = ProjectFiles();

        ApplyVerdict.Answer answer;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        using (var watching = database.OpenConnection())
        using (ProjectApplyLease.TryAcquire(_fwDataPath)!)
        {
            var version = DataVersion(watching);
            answer = ApplyVerdict.Read(_fwDataPath, proposalId, actor);
            Assert.Equal(version, DataVersion(watching));
        }

        Assert.Equal(files, ProjectFiles());
        Assert.True(answer.Unknown is null, answer.Unknown);
        var heading = PageHeading(proposalId, actor);
        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
            _fwDataPath, proposalId, null, actor, new ApplyAttribution("Apply")));
        if (expected is not null) Assert.NotEqual("Nothing needs you.", heading);
        else if (state == "green") Assert.Equal("Nothing needs you.", heading);
        Assert.Equal(expected, applied.Refusal?.Code);
        Assert.Equal(applied.Refusal?.Code, answer.Refusal?.Code);
        Assert.Equal(applied.Refusal?.Message, answer.Refusal?.Message);
    }

    [Fact]
    public void EveryRefusalCodeOfApplyHasARowOrSaysWhyItCannot()
    {
        var all = typeof(RefusalCodes).GetFields()
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(code => code.StartsWith("apply.", StringComparison.Ordinal));
        var rows = Rows.Select(row => row.Code).OfType<string>().ToHashSet(StringComparer.Ordinal);

        Assert.Empty(all.Where(code => !rows.Contains(code) && !NotAsked.ContainsKey(code)).Order(StringComparer.Ordinal));
        Assert.Empty(rows.Intersect(NotAsked.Keys));
    }

    // Null where the Proposal has no Trial report to read.
    private string? PageHeading(string proposalId, Actor actor)
    {
        var shown = SIL.Motif.Commands.Review.ProposalTrialReads.Run(
            new ProposalTrialRequest(_fwDataPath, proposalId), actor);
        return shown.Succeeded ? (string?)JsonNode.Parse(shown.Value!.Json)!["page"]?["heading"] : null;
    }

    private string Arrange(string state)
    {
        if (state.StartsWith("draft", StringComparison.Ordinal)) return Draft(state == "draft-with-rationale");
        var causes = state.Split('+');
        var proposalId = causes[0] switch
        {
            "green" or "never-tried" or "old-baseline" or "old-revision" or "loss" or "unmeasured" or "working-set" or
                "failed-latest" or "running-latest" or "other-build" or "no-build" or "declined" or "applied" or
                "marker" or "no-evidence" or "regression" or "gate-undeclared" or "restored" or
                "sense-gone" => FinalizeAndTrial("verdict", "verdict gloss"),
            _ => ProposalFor(causes[0], "verdict"),
        };
        if (causes[0] is not ("never-tried" or "uncited" or "text-delete-person" or "text-selected" or "missing-guide"))
        {
            using (var database = ProjectMotifDatabase.Open(_fwDataPath))
                if (causes[0] != "no-evidence") RecordAssessment(proposalId, new SIL.Motif.Worker.Store.ProposalRepository(database)
                    .Get(CanonicalId.Parse(proposalId)).IntentDigest!, "Correctness", ("alpha", true));
            RecordGate(proposalId, "green");
        }
        foreach (var cause in causes) Add(proposalId, cause);
        return proposalId;
    }

    // A Draft apply would finalize itself, never tried.
    private string Draft(bool rationale)
    {
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var made = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, "unfinished", null),
            TestActors.Person);
        Assert.True(made.Succeeded, made.Refusal?.Message);
        Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, "unfinished",
            CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "draft gloss"),
            TestActors.Person).Succeeded);
        if (rationale) DraftRationale.Author(_fwDataPath, "unfinished", "Clarify the gloss", "Exercise apply.");
        return made.Value!.ProposalId;
    }

    private void Add(string proposalId, string cause)
    {
        switch (cause)
        {
            case "old-baseline" or "old-revision" or "loss" or "unmeasured" or "working-set" or "failed-latest" or
                "running-latest":
                RecordGate(proposalId, cause);
                break;
            case "other-build":
                Store("UPDATE Jobs SET ResultJson = json_set(ResultJson, '$.build.motifSourceSha', '" +
                    new string('a', 40) + "') WHERE json_extract(ResultJson, '$.build') IS NOT NULL");
                break;
            case "no-build":
                Store("UPDATE Jobs SET ResultJson = json_remove(ResultJson, '$.build') " +
                    "WHERE json_extract(ResultJson, '$.build') IS NOT NULL");
                break;
            case "declined":
                var declined = ProposalLifecycleCommand.Decline(
                    new DeclineProposalRequest(_fwDataPath, proposalId), TestActors.Person);
                Assert.True(declined.Succeeded, declined.Refusal?.Message);
                break;
            case "applied":
                var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
                    _fwDataPath, proposalId, null, TestActors.Person, new ApplyAttribution("Apply")));
                Assert.True(applied.Succeeded, applied.Refusal?.Message);
                break;
            case "regression":
                WriteConfiguration(gateOnRegression: true);
                PromotePrevious(("alpha", true));
                RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", false));
                break;
            case "gate-undeclared":
                File.WriteAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"), "");
                break;
            case "restored":
                var saved = File.ReadAllBytes(_fwDataPath);
                Add(proposalId, "applied");
                File.WriteAllBytes(_fwDataPath, saved);
                break;
            case "sense-gone":
                var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
                using (var lease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
                using (var cache = loader.LoadCacheForWrite(_fwDataPath, lease))
                {
                    SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                        cache.ServiceLocator.GetInstance<SIL.LCModel.ILexSenseRepository>()
                            .GetObject(_seed.FirstSenseId).Delete());
                    loader.Save(cache);
                }
                break;
            case "marker":
                ProjectReconciliationMarker.Mark(_fwDataPath);
                break;
            case "pending":
                var pending = ProjectStoreCommand.Run(_fwDataPath, ProductVersion, (database, _) =>
                    CommandOutcome<string>.Success(PendingChanges.EnsurePendingDraft(database,
                        new SIL.Motif.Worker.Store.ProposalRepository(database), TestActors.Person))).Value!;
                Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath, ProductVersion, pending,
                    CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag, "pending gloss"),
                    TestActors.Person).Succeeded);
                break;
        }
    }

    private void Store(string sql)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        Assert.True(command.ExecuteNonQuery() > 0, sql);
    }

    private static long DataVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version";
        return (long)command.ExecuteScalar()!;
    }

    // The project's own files, without the store, whose commits the version above counts.
    private string[] ProjectFiles() => Directory.EnumerateFiles(Path.GetDirectoryName(_fwDataPath)!)
        .Where(path => !path.Contains(".sqlite", StringComparison.Ordinal) && !path.Contains(".db", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal)
        .Select(path => path + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))))
        .ToArray();
}
