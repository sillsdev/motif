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
using SIL.Motif.Worker.Store;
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
        ("pattern-kept", false, null),
        ("pattern-kept", true, null),
        ("pattern-stale", false, "apply.stale-links"),
        ("pattern-stale", true, "apply.stale-links"),
        ("pattern-dangling", false, "apply.dangling-links"),
        ("pattern-dangling", true, "apply.dangling-links"),
        ("pattern-already-stale", false, null),
        ("pattern-already-stale", true, null),
        ("missing-prerequisite", false, "apply.precondition-failed"),
        ("missing-prerequisite", true, "apply.precondition-failed"),
        ("draft", false, "draft.invalid"),
        ("draft", true, "draft.invalid"),
        ("draft-with-rationale", false, "apply.dry-run-missing"),
        ("draft-with-rationale", true, "apply.dry-run-missing"),
    ];

    // Refusals of apply no row can ask for, each with why.
    private static readonly Dictionary<string, string> NotAsked = new[]
    {
        (Why: "It happens only to a running Apply: another Apply or FieldWorks takes the project, the Proposal " +
                "changes under it, or a save, a reopen or a store write fails",
            Codes: new[] { RefusalCodes.ApplyInProgress, RefusalCodes.ApplyProjectInUse, RefusalCodes.ApplyChangesChanged, RefusalCodes.ApplyNotSaved, RefusalCodes.ApplyReopenFailed }),
        (Why: "Apply's answer to an operation that throws. The shared fit check asks the custom-field cases " +
                "beforehand; where the page runs the operations, a throw is said as Not known",
            Codes: new[] { RefusalCodes.ApplyDrift }),
        (Why: "It is about what the caller of apply types",
            Codes: new[] { RefusalCodes.ApplyAutonomousForce, RefusalCodes.ApplyMessageInvalid, RefusalCodes.ApplyMessageRequired }),
        (Why: "Checked only for an Apply asked to leave a note, which the page's command does not; the page says " +
                "the Notebook is missing, pinned by AProjectWithNoNotebookIsSaidBeforeAnApplyIsAskedForANote",
            Codes: new[] { RefusalCodes.ApplyNoteUnavailable }),
        (Why: "Asked beforehand through the applied log; no state built here records one Proposal with other content",
            Codes: new[] { RefusalCodes.ApplyAppliedContentMismatch }),
        (Why: "Only the one shared call that weighs the evidence gives it, so no order of it is written twice",
            Codes: new[] { RefusalCodes.ApplyDroppedGrammar, RefusalCodes.ApplyOrphanedAnswerOperations, RefusalCodes.ApplyPendingCorrections, RefusalCodes.ApplyRegression, RefusalCodes.ApplyTrialLimited, RefusalCodes.ApplyUnmeasuredWords }),
        (Why: "The shared fit check gives it; no state built here passes the checks before it",
            Codes: new[] { RefusalCodes.ApplyChangeNoLongerFits, RefusalCodes.ApplyChangeUncertain }),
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
            _ when causes[0].StartsWith("pattern", StringComparison.Ordinal) => PatternProposal(causes[0]),
            "missing-prerequisite" => AfterARestore(required => FinalizeAndTrial("verdict", draft =>
            {
                GlossOnly(draft);
                using var database = ProjectMotifDatabase.Open(_fwDataPath);
                var repository = new ProposalRepository(database);
                var document = ProposalCommands.DeserializeDraft(repository.GetDraft(draft).ProposalJson!);
                document.Requires.Add(required);
                repository.SaveDraft(draft, ProposalCommands.SerializeDraft(document));
            })),
            "green" or "never-tried" or "old-baseline" or "old-revision" or "loss" or "unmeasured" or "working-set" or
                "failed-latest" or "running-latest" or "other-build" or "no-build" or "declined" or "applied" or
                "marker" or "no-evidence" or "regression" or "gate-undeclared" or "restored" or
                "sense-gone" => FinalizeAndTrial("verdict", "verdict gloss"),
            _ => ProposalFor(causes[0], "verdict"),
        };
        if (causes[0] is not ("never-tried" or "uncited" or "text-delete-person" or "text-selected" or "missing-guide"))
        {
            using (var database = ProjectMotifDatabase.Open(_fwDataPath))
                if (causes[0] != "no-evidence") RecordAssessment(proposalId, new ProposalRepository(database)
                    .Get(CanonicalId.Parse(proposalId)).IntentDigest!, "Correctness", ("alpha", true));
            RecordGate(proposalId, "green");
        }
        foreach (var cause in causes) Add(proposalId, cause);
        return proposalId;
    }

    [Fact]
    public void AProjectWithNoNotebookIsSaidBeforeAnApplyIsAskedForANote()
    {
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        Edit(cache => SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.LangProject.ResearchNotebookOA = null));
        Capture();
        var proposalId = Arrange("green");

        var answer = ApplyVerdict.Read(_fwDataPath, proposalId, TestActors.Person);
        var shown = SIL.Motif.Commands.Review.ProposalTrialReads.Run(
            new ProposalTrialRequest(_fwDataPath, proposalId), TestActors.Person);
        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
            _fwDataPath, proposalId, null, TestActors.Person, new ApplyAttribution("Apply", WriteNote: true)));

        Assert.True(answer.NoNotebook);
        Assert.Null(answer.Refusal);
        Assert.Contains("no Research Notebook", JsonNode.Parse(shown.Value!.Json)!["page"]!["notes"]!.ToJsonString());
        Assert.Equal(RefusalCodes.ApplyNoteUnavailable, refused.Refusal?.Code);
    }

    // A Guide section with one ambiguity pattern over three stems, applied, then a Proposal beside it.
    private string PatternProposal(string state)
    {
        var entries = new List<Guid>();
        var analyses = new List<string>();
        var lexicon = Guid.Empty;
        Edit(cache =>
        {
            lexicon = cache.LangProject.LexDbOA.Guid;
            SeededGdrs.Seed(cache);
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var form in new[] { "tt", "t", "ttt" })
                {
                    var entry = cache.ServiceLocator.GetInstance<SIL.LCModel.ILexEntryFactory>().Create();
                    var allomorph = cache.ServiceLocator.GetInstance<SIL.LCModel.IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = allomorph;
                    allomorph.Form.set_String(cache.DefaultVernWs, form);
                    var analysis = cache.ServiceLocator.GetInstance<SIL.LCModel.IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(analysis);
                    entries.Add(entry.Guid);
                    analyses.Add(CanonicalId.FromGuid(analysis.Guid).Value);
                }
            });
        });
        Capture();
        var added = GuidePatternCommands.Add(new GuidePatternAddRequest(_fwDataPath, "GDR-2",
            [analyses[0] + "+" + analyses[1], analyses[2]]), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Person, null));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied, applied.Value.Summary);
        if (state == "pattern-already-stale") Edit(cache => SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(
            cache.ActionHandlerAccessor, () => AddClaim(cache, "A claim changed outside Motif.")));
        Capture();

        return FinalizeAndTrial("verdict", draft =>
        {
            if (state == "pattern-stale")
            {
                var edit = GdrEditCommands.Edit(new GdrEditRequest(_fwDataPath, "GDR-2",
                    "## How it works\n\nThe claim changed.", draft), TestActors.Person);
                Assert.True(edit.Succeeded, edit.Refusal?.Message);
            }
            GlossOnly(draft);
            if (state != "pattern-dangling") return;
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var repository = new ProposalRepository(database);
            var document = ProposalCommands.DeserializeDraft(repository.GetDraft(draft).ProposalJson!);
            document.Operations.Add(new DraftOperation
            {
                OperationId = CanonicalId.Mint("operation/").Value,
                Kind = "lexical/lexEntry/remove",
                Target = CanonicalId.FromGuid(entries[2]).Value,
                After = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
                {
                    ["lexicon"] = System.Text.Json.JsonSerializer.SerializeToElement(CanonicalId.FromGuid(lexicon).Value),
                },
            });
            repository.SaveDraft(draft, ProposalCommands.SerializeDraft(document));
        });
    }

    private void GlossOnly(string draft) => Assert.True(ProposalCommands.AddSetGloss(new AddSetGlossRequest(_fwDataPath,
        ProductVersion, draft, CanonicalId.FromGuid(_seed.FirstSenseId).Value, NewLangProjFixture.AnalysisTag,
        "verdict gloss"), TestActors.Person).Succeeded);

    private static void AddClaim(SIL.LCModel.LcmCache cache, string text)
    {
        var section = cache.ServiceLocator.GetInstance<SIL.LCModel.ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-2");
        section.DiscussionOA ??= cache.ServiceLocator.GetInstance<SIL.LCModel.IStTextFactory>().Create();
        var paragraph = cache.ServiceLocator.GetInstance<SIL.LCModel.IStTxtParaFactory>().Create();
        section.DiscussionOA.ParagraphsOS.Add(paragraph);
        paragraph.Contents = SIL.LCModel.Core.Text.TsStringUtils.MakeString(text, cache.DefaultAnalWs);
    }

    private void Capture()
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    private void Edit(Action<SIL.LCModel.LcmCache> edit)
    {
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
        using var cache = loader.LoadCacheForWrite(_fwDataPath, lease);
        edit(cache);
        loader.Save(cache);
    }

    // A Proposal tried while its prerequisite was applied, on a project then restored from before that Apply.
    private string AfterARestore(Func<string, string> make)
    {
        var before = File.ReadAllBytes(_fwDataPath);
        var required = FinalizeAndTrial("required", "required gloss");
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            RecordAssessment(required, new ProposalRepository(database).Get(CanonicalId.Parse(required)).IntentDigest!,
                "Correctness", ("alpha", true));
        RecordGate(required, "green");
        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
            _fwDataPath, required, null, TestActors.Person, new ApplyAttribution("Apply")));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Capture();
        var proposalId = make(required);
        File.WriteAllBytes(_fwDataPath, before);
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
                        new ProposalRepository(database), TestActors.Person))).Value!;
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

    [Fact]
    public void TryingAProposalThatAddsAWritingSystemLeavesProjectAndSharedWritingSystemsUnchanged()
    {
        var analyses = new List<string>();
        var langProjectId = Guid.Empty;
        Edit(cache =>
        {
            langProjectId = cache.LangProject.Guid;
            SeededGdrs.Seed(cache);
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var form in new[] { "tt", "t", "ttt" })
                {
                    var entry = cache.ServiceLocator.GetInstance<SIL.LCModel.ILexEntryFactory>().Create();
                    var allomorph = cache.ServiceLocator.GetInstance<SIL.LCModel.IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = allomorph;
                    allomorph.Form.set_String(cache.DefaultVernWs, form);
                    var analysis = cache.ServiceLocator.GetInstance<SIL.LCModel.IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(analysis);
                    analyses.Add(CanonicalId.FromGuid(analysis.Guid).Value);
                }
            });
        });
        Capture();
        var added = GuidePatternCommands.Add(new GuidePatternAddRequest(_fwDataPath, "GDR-2",
            [analyses[0] + "+" + analyses[1], analyses[2]]), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(_fwDataPath, null, null, TestActors.Person, null));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Capture();

        var proposal = FinalizeAndTrial("add-ws", draft =>
        {
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var repository = new ProposalRepository(database);
            var document = ProposalCommands.DeserializeDraft(repository.GetDraft(draft).ProposalJson!);
            document.ContractVersions.TryAdd("writingSystems", "1.0");
            document.Operations.Add(new DraftOperation
            {
                OperationId = CanonicalId.Mint("operation/").Value,
                Kind = SIL.Motif.Runner.Operations.LangProjectVernacularWritingSystemOperationKinds.AddVernacular,
                Target = CanonicalId.FromGuid(langProjectId).Value,
                After = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal)
                {
                    ["ws"] = System.Text.Json.JsonSerializer.SerializeToElement("qaa-Latn"),
                },
            });
            repository.SaveDraft(draft, ProposalCommands.SerializeDraft(document));
        });
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            RecordAssessment(proposal, new ProposalRepository(database)
                .Get(CanonicalId.Parse(proposal)).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposal, "green");

        var projectWsDir = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "WritingSystemStore");
        var sharedWsDir = (SIL.LCModel.Utils.SingletonsContainer.Item(
            typeof(SIL.LCModel.Core.WritingSystems.CoreGlobalWritingSystemRepository).FullName!) as
            SIL.LCModel.Core.WritingSystems.CoreGlobalWritingSystemRepository)?.PathToWritingSystems;
        Assert.NotNull(sharedWsDir);
        var projectBefore = SnapshotDirectory(projectWsDir);
        var sharedBefore = SnapshotDirectory(sharedWsDir!);

        var verdict = ApplyVerdict.Read(_fwDataPath, proposal, TestActors.Person);

        Assert.Null(verdict.Unknown);
        Assert.True(verdict.Refusal is null, verdict.Refusal?.Code + ": " + verdict.Refusal?.Message);
        Assert.Equal(projectBefore, SnapshotDirectory(projectWsDir));
        Assert.Equal(sharedBefore, SnapshotDirectory(sharedWsDir!));
        Assert.False(File.Exists(Path.Combine(projectWsDir, "qaa-Latn.ldml")));
        Assert.False(File.Exists(Path.Combine(sharedWsDir!, "qaa-Latn.ldml")));
    }

    private static Dictionary<string, string> SnapshotDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .ToDictionary(
                path => Path.GetRelativePath(directory, path),
                path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),
                StringComparer.Ordinal);
    }
}
