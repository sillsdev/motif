using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Contract.Jobs;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ProposalStandingsCommandTests : IDisposable
{
    private static readonly JsonSerializerOptions DraftOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _root = MachineScope.Scratch("SIL.Motif.ProposalStandingsTests",
        Guid.NewGuid().ToString("N"));

    public ProposalStandingsCommandTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ListsThePendingDraftUnderNotAppliedYet()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = CanonicalId.Mint("proposal/");
        new ProposalRepository(fixture.Database).CreateDraft(PendingChanges.DraftName, id,
            JsonSerializer.Serialize(GlossDraft(id, "pending"), DraftOptions), TestActors.Person.Identity, ProposalRoles.PendingChanges);

        var standings = Read(fixture);

        var card = Assert.Single(standings.Proposals);
        Assert.True(card.IsPendingDraft);
        Assert.Equal(ProposalGroup.NotAppliedYet, card.Group);
        Assert.Null(card.Trial);
    }

    [Fact]
    public void AProposalWithACurrentTrialWaitsForYou()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "trial-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], allWords: true, baselineAssessmentIds: [before]);

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(ProposalGroup.WaitingForYou, card.Group);
        Assert.Equal(TrialFreshness.Current, card.Trial!.Freshness);
        Assert.Equal("trial", card.Trial.JobId);
        Assert.False(card.Trial.LostApprovedKnown);
    }

    [Fact]
    public void AWorkingSetTrialNeverMakesAProposalCurrentOrWaitForYou()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "trial-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], baselineAssessmentIds: [before],
            sample: TrialSampleKind.WorkingSet);

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(ProposalGroup.NeedsAnotherTry, card.Group);
        Assert.Equal(TrialStandingKind.WorkingSetOnly, card.Standing.Kind);
        Assert.True(card.Standing.CanTryAgain);
        Assert.False(card.Trial!.ApprovedKept.HasAfter);
    }

    [Fact]
    public void ATrialThatCouldNotCheckDroppedGrammarIsGroupedAsNeedingAnotherTry()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "trial-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], recordDroppedGrammar: false, baselineAssessmentIds: [before]);

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(ProposalGroup.NeedsAnotherTry, card.Group);
        Assert.Equal(TrialStaleReason.DroppedGrammarNotChecked, card.Standing.Reason);
        Assert.True(card.Standing.CanTryAgain);
    }

    [Fact]
    public void StoredTrialWorkIsIncludedInTheProposalSummary()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordWorkAssessment(proposal, "before", true, "matching");
        fixture.RecordWorkAssessment(proposal, "after", false, "matching");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"],
            baselineAssessmentIds: ["before"]);

        var standings = Read(fixture);
        using var json = JsonDocument.Parse(ProjectionJson.Serialize(standings));
        var trial = Assert.Single(json.RootElement.GetProperty("proposals").EnumerateArray()).GetProperty("trial");
        var work = trial.GetProperty("work");

        Assert.False(work.TryGetProperty("baselineWork", out _));
        Assert.False(work.TryGetProperty("trialParserWork", out _));
        Assert.Equal(10, work.GetProperty("percentChange").GetDouble());
        Assert.False(work.GetProperty("workIncreaseWarning").GetBoolean());
        var card = Assert.Single(standings.Proposals);
        var withoutWork = standings with { Proposals = [card with { Trial = card.Trial! with { Work = null } }] };
        using var emptyJson = JsonDocument.Parse(ProjectionJson.Serialize(withoutWork));
        var emptyTrial = Assert.Single(emptyJson.RootElement.GetProperty("proposals").EnumerateArray())
            .GetProperty("trial");
        Assert.False(emptyTrial.TryGetProperty("work", out _));
    }

    [Fact]
    public void AProposalWhoseBaselineMovedNeedsAnotherTry()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z",
            semanticDigest: "sha256:" + new string('2', 64));

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(ProposalGroup.NeedsAnotherTry, card.Group);
        Assert.Equal(TrialFreshness.BaselineMoved, card.Trial!.Freshness);
    }

    [Fact]
    public void ANeverTriedProposalIsInItsOwnGroupNotNeedsAnotherTry()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        fixture.SaveProposal();

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(ProposalGroup.NotTried, card.Group);
        Assert.Equal(TrialStanding.NotTried, card.Standing);
        Assert.Null(card.Trial);
    }

    [Fact]
    public void FinalizedProposalReportsItsFirstRecordedRevisionTime()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        fixture.SaveProposal();

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.NotNull(card.FirstFinalizedUtc);
        Assert.Null(card.Builder);
        Assert.Null(card.Model);
        Assert.Null(card.Question);
    }

    [Fact]
    public void AnOpenProposalRemainsUnreadUntilItsReadMarkNamesItsLatestRevision()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();

        Assert.True(Assert.Single(Read(fixture).Proposals).IsUnread);
        SIL.Motif.Commands.Review.ReviewMarks.Put(fixture.Database, proposal.Id.Value,
            ReviewMarkKeys.ProposalRead, proposal.Digest, "none");
        Assert.False(Assert.Single(Read(fixture).Proposals).IsUnread);

        var newer = "sha256:" + new string('9', 64);
        new ProposalRepository(fixture.Database).SaveRevision(
            new ProposalRevisionRecord(proposal.Id, newer, proposal.Json, "proposed", null, null, null), TestActors.Person.Identity);

        Assert.True(Assert.Single(Read(fixture).Proposals).IsUnread);
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("rejected")]
    [InlineData("superseded")]
    [InlineData("withdrawn")]
    public void AClosedProposalIsNeverUnreadEvenWithNoReadMark(string status)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        new ProposalRepository(fixture.Database).SetStatus(proposal.Id, status,
            status == "superseded" ? "proposal/other" : null);

        var card = Assert.Single(Read(fixture, includeSetAside: true).Proposals);

        Assert.Equal(status, card.Status);
        Assert.False(card.IsUnread);
    }

    [Fact]
    public void EachCardCarriesTheStandingTheSharedRuleGivesItsTrial()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var current = fixture.SaveProposal();
        var failed = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(current, "trial-root", AssessmentKinds.Coverage);
        fixture.CreateJob(current.Json, "2026-09-24T11:00:00Z", "ok", ["trial-root"], baselineAssessmentIds: [before]);
        fixture.CreateTerminalJob(failed.Json, "2026-09-24T11:00:00Z", "bad", JobStatus.Failed,
            JobFailureCategory.Unknown);

        var cards = Read(fixture).Proposals.ToDictionary(card => card.ProposalId);

        Assert.Equal(TrialStanding.Current, cards[current.Id.Value].Standing);
        Assert.Equal(ProposalGroup.WaitingForYou, cards[current.Id.Value].Group);
        Assert.Equal(TrialStanding.Failed, cards[failed.Id.Value].Standing);
        Assert.Equal(ProposalGroup.NeedsAnotherTry, cards[failed.Id.Value].Group);
    }

    [Fact]
    public void NumbersPairTheProjectsAndTheTrials()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.Coverage, "no-analysis");
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.Coverage, "analysed");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], allWords: true);

        var summary = Assert.Single(Read(fixture).Proposals).Trial!;

        Assert.True(summary.TextCoveragePercent.HasAfter);
        Assert.NotEqual(summary.TextCoveragePercent.Before, summary.TextCoveragePercent.After);
        Assert.True(summary.TextCoveragePercent.Moved);
        Assert.True(summary.ApprovedTotal.HasAfter);
    }

    [Fact]
    public void ATrialOverOnlyTheTouchedWordsPairsTheTotalsToo()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.Coverage, "no-analysis");
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.Coverage, "analysed");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], allWords: false);

        var summary = Assert.Single(Read(fixture).Proposals).Trial!;

        Assert.Equal(TrialWordScope.ChosenWords, summary.WordScope);
        Assert.True(summary.TextCoveragePercent.HasAfter);
        Assert.True(summary.ApprovedKept.HasAfter);
    }

    [Fact]
    public void ADefaultSelectionTrialDoesNotMakeEveryProposalOverlap()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var first = fixture.SaveProposal();
        var second = fixture.SaveProposal();
        fixture.CreateDefaultSelectionJob(first.Json, "2026-09-24T11:00:00Z", "first", []);
        fixture.CreateDefaultSelectionJob(second.Json, "2026-09-24T11:05:00Z", "second", []);

        var cards = Read(fixture).Proposals;

        Assert.All(cards, card => Assert.Equal(TrialWordScope.DefaultSelection, card.Trial!.WordScope));
        Assert.All(cards, card => Assert.DoesNotContain(
            cards.Single(other => other.ProposalId != card.ProposalId).ProposalId, card.AlsoChangedBy));
    }

    [Fact]
    public void TwoProposalsChangingOneWordNameEachOther()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var first = fixture.SaveProposal();
        var second = fixture.SaveProposal();
        fixture.CreateJob(first.Json, "2026-09-24T11:00:00Z", "first", []);
        fixture.CreateJob(second.Json, "2026-09-24T11:05:00Z", "second", []);

        var cards = Read(fixture).Proposals;

        Assert.Equal(2, cards.Count);
        foreach (var card in cards)
        {
            var other = cards.Single(candidate => candidate.ProposalId != card.ProposalId);
            Assert.Equal([other.ProposalId], card.AlsoChangedBy);
        }
    }

    [Fact]
    public void SetAsideIsCountedNotListedByDefault()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        fixture.SaveProposal();
        var done = CanonicalId.Mint("proposal/");
        var json = ProposalCommands.BuildProposalJson(GlossDraft(done, "done"));
        new ProposalRepository(fixture.Database).SaveRevision(new ProposalRevisionRecord(done,
            IntentDigest.Compute(ProposalJsonParser.Parse(json)), json, "applied", "Done", null, null), TestActors.Person.Identity);

        var hidden = Read(fixture);
        var shown = Read(fixture, includeSetAside: true);

        Assert.Equal(1, hidden.SetAsideCount);
        Assert.DoesNotContain(hidden.Proposals, card => card.Group == ProposalGroup.SetAside);
        Assert.Contains(shown.Proposals, card => card.Group == ProposalGroup.SetAside && card.Label == "Done");
    }

    [Fact]
    public void ADeferredProposalIsStillOpenAndAClosedOneIsCountedAsClosed()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var deferred = fixture.SaveProposal();
        var withdrawn = fixture.SaveProposal();
        var repository = new ProposalRepository(fixture.Database);
        repository.SetStatus(deferred.Id, "deferred", null);
        repository.SetStatus(withdrawn.Id, "withdrawn", null);

        var standings = Read(fixture);

        var card = Assert.Single(standings.Proposals);
        Assert.Equal(deferred.Id.Value, card.ProposalId);
        Assert.Equal(ProposalGroup.NotTried, card.Group);
        Assert.False(card.IsDraft);
        Assert.Equal(1, standings.SetAsideCount);
    }

    [Fact]
    public void ChangeKindsCountRulesAllomorphsAndApprovedParses()
    {
        var id = CanonicalId.Mint("proposal/");
        var draft = GlossDraft(id, "x");
        draft.Operations.Clear();
        draft.ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal)
            { ["grammar"] = "1.0", ["lexical"] = "1.0", ["analysis"] = "1.0" };
        draft.Operations.Add(Operation("grammar/phPhonData/createPhonRules"));
        draft.Operations.Add(Operation("grammar/phPhonData/createPhonRules"));
        draft.Operations.Add(Operation("lexical/lexEntry/createLexemeForm"));
        draft.Operations.Add(Operation(WfiAnalysisOperationKinds.AddRefEvaluations,
            new { member = HumanEvaluationPayload.Approves, note = HumanEvaluationPayload.Disapproves }));
        draft.Operations.Add(Operation("grammar/phTerminalUnit/setName"));

        var kinds = ProposalStandingsCommand.ChangeKinds(
            ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft)));

        Assert.Equal(["rule:2", "allomorph:1", "parse-approved:1", "change:1"],
            kinds.Select(kind => $"{kind.Kind}:{kind.Count}"));
        Assert.Equal(["2 rules", "1 allomorph", "1 parse approved", "1 change"], kinds.Select(kind => kind.Text));
    }

    [Fact]
    public void SeveralApprovedParsesReadInThePlural()
    {
        var id = CanonicalId.Mint("proposal/");
        var draft = GlossDraft(id, "x");
        draft.Operations.Clear();
        draft.ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["analysis"] = "1.0" };
        for (var i = 0; i < 3; i++)
            draft.Operations.Add(Operation(WfiAnalysisOperationKinds.AddRefEvaluations,
                new { member = HumanEvaluationPayload.Approves }));

        var kinds = ProposalStandingsCommand.ChangeKinds(
            ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft)));

        Assert.Equal("3 parses approved", Assert.Single(kinds).Text);
    }

    [Fact]
    public void ARunningTrialIsMarkedSoNoSecondOneIsOffered()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateRunningJob(proposal.Json, "2026-09-24T11:00:00Z", "running");

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(ProposalGroup.NeedsAnotherTry, card.Group);
        Assert.Equal(TrialFreshness.Incomplete, card.Trial!.Freshness);
        Assert.Equal(TrialStanding.Trying, card.Standing);
    }

    [Fact]
    public void AChangedProposalNeedsAnotherTry()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = CanonicalId.Mint("proposal/");
        var repository = new ProposalRepository(fixture.Database);
        repository.CreateDraft(PendingChanges.DraftName, id, JsonSerializer.Serialize(GlossDraft(id, "before"), DraftOptions), TestActors.Person.Identity,
            ProposalRoles.PendingChanges);
        fixture.CreateJob(ProposalCommands.BuildProposalJson(GlossDraft(id, "before")), "2026-09-24T11:00:00Z",
            "trial", []);
        repository.SaveDraft(PendingChanges.DraftName, JsonSerializer.Serialize(GlossDraft(id, "after"), DraftOptions));

        var card = Assert.Single(Read(fixture).Proposals);

        Assert.Equal(TrialFreshness.ProposalChanged, card.Trial!.Freshness);
        Assert.Equal(ProposalGroup.NotAppliedYet, card.Group);
    }

    [Fact]
    public void AReopenedProposalIsListedNotSetAside()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var path = fixture.Project.FullFwDataPath;
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var reopened = ProposalCommands.Reopen(new SIL.Motif.Commands.Requests.ReopenRequest(path, version,
            "again", proposal.Id.Value), TestActors.Person);
        Assert.True(reopened.Succeeded, reopened.Refusal?.Message);

        var standings = Read(fixture, includeSetAside: true);

        var card = Assert.Single(standings.Proposals);
        Assert.NotEqual(ProposalGroup.SetAside, card.Group);
        Assert.Equal(0, standings.SetAsideCount);
    }

    [Fact]
    public void LatestForAllMatchesLatestForEachProposal()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var first = fixture.SaveProposal();
        var second = fixture.SaveProposal();
        fixture.CreateJob(first.Json, "2026-09-24T11:00:00Z", "first-old", []);
        fixture.CreateJob(first.Json, "2026-09-24T12:00:00Z", "first-new", []);
        fixture.CreateJob(second.Json, "2026-09-24T11:30:00Z", "second", []);

        var all = Trials.LatestForAll(fixture.Database, fixture.Project);

        Assert.Equal(2, all.Count);
        Assert.Equal("first-new", all[first.Id.Value].JobId);
        Assert.Equal("second", all[second.Id.Value].JobId);
        Assert.Equal(Trials.LatestFor(fixture.Database, fixture.Project, first.Id.Value)!.JobId,
            all[first.Id.Value].JobId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static ProposalStandings Read(TrialsTests.ProjectFixture fixture, bool includeSetAside = false)
    {
        var result = ProposalStandingsCommand.Read(fixture.Database, fixture.Project, includeSetAside, FakeParser.ExecutablePath);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }

    private static DraftOperation Operation(string kind, object? after = null)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(after ?? new { }));
        return new DraftOperation
        {
            OperationId = CanonicalId.Mint("operation/").Value,
            Kind = kind,
            Target = CanonicalId.Mint("lexSense/").Value,
            After = document.RootElement.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal),
        };
    }

    private static DraftDocument GlossDraft(CanonicalId proposalId, string text) => new()
    {
        ProposalId = proposalId.Value,
        ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
        Operations = [Operation("lexical/lexSense/setGloss", new { ws = "en", text })],
    };
}
