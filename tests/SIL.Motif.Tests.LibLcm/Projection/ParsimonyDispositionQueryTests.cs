using System.Text.Json;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Projection.HumanJudgments;
using Xunit;

namespace SIL.Motif.Tests.LibLcm.Projection;

[Trait("MotifTestLevel", "Unit")]
public sealed class ParsimonyDispositionQueryTests
{
    private static readonly string ProjectId = Id();
    private static readonly string SubjectId = Id();
    private const string MeasureId = "P-adhoc-duplicate";

    [Theory]
    [InlineData(ParsimonyDispositionKind.Keep, "suppressed")]
    [InlineData(ParsimonyDispositionKind.Defer, "suppressed")]
    [InlineData(ParsimonyDispositionKind.Fix, "active")]
    [InlineData(ParsimonyDispositionKind.Ask, "active")]
    public void EffectiveDispositionPartitionsOnlyKeepAndDefer(ParsimonyDispositionKind kind, string state)
    {
        var judgment = Disposition([], kind, reason: null, evidence: FindingDigest);

        var result = Query([judgment], Finding());

        var row = Assert.Single(result.Findings);
        Assert.Equal(state, row.State);
        Assert.Equal(HumanJudgmentCodec.LogicalDigest(judgment), Assert.Single(row.CurrentHeads!).ContentDigest);
        Assert.Equal(kind is ParsimonyDispositionKind.Keep or ParsimonyDispositionKind.Defer ? 1 : 0,
            result.SuppressedCount);
        Assert.Null(Assert.Single(result.Findings).Reason);
    }

    [Fact]
    public void DuplicateAllomorphGroupMatchesAffixProcessMembers()
    {
        var first = Guid.Parse("04490809-320d-47c7-9efa-4633fdbe95de");
        var second = Guid.Parse("f125c7bd-edc3-4282-aa43-c1f48f026caa");
        var measureId = "P-allo-duplicate-form";
        var finding = new ParsimonyFinding(
            measureId + ":duplicate",
            measureId,
            ParsimonyAxis.Parsimony,
            ParsimonyTier.Static,
            new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group,
                "entry/00000000-0000-0000-0000-000000000001/duplicate-forms/example",
                GroupKind: ParsimonyGroupKind.AllomorphDuplicateForms),
            "entry/00000000-0000-0000-0000-000000000001",
            new ParsimonyMeasureNumber(1, 2, "allomorphs"),
            new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.RankedOnly, null, "1"),
            FindingDigest,
            [EvidenceReference(first), EvidenceReference(second)],
            "P-test",
            [],
            ParsimonyVerification.NotRun);
        var group = new GroupJudgmentSubject(measureId, JudgmentGroupRole.DuplicatePair,
        [
            new JudgmentObject("MoAffixProcess", CanonicalId.FromGuid(first).Value),
            new JudgmentObject("MoAffixAllomorph", CanonicalId.FromGuid(second).Value),
        ]);
        var judgment = NewJudgment(Id(), [], new DispositionJudgment(group, measureId,
            ParsimonyDispositionKind.Keep, FindingDigest, MeasureCatalog.Find(measureId)!.QueryId!, "duplicate forms", "Duplicate forms"),
            "reviewed duplicate pair");

        var result = Query([judgment], finding);

        Assert.Equal("suppressed", Assert.Single(result.Findings).State);
        Assert.Equal("reviewed duplicate pair", Assert.Single(result.Findings).Reason);
        Assert.Equal(1, result.SuppressedCount);
        Assert.Equal("suppressed", Assert.Single(result.History).State);
    }

    [Theory]
    [InlineData("MoStemAllomorph")]
    [InlineData("MoAffixAllomorph")]
    [InlineData("MoAffixProcess")]
    public void AKeepOnAnAllomorphSuppressesItsFindingForEveryAllomorphClass(string className)
    {
        var measureId = "P-allo-duplicate-form";
        var finding = new ParsimonyFinding(measureId + ":item", measureId, ParsimonyAxis.Parsimony,
            ParsimonyTier.Static,
            new ParsimonyFindingAttachment(ParsimonyAttachmentKind.AuthoredObject, SubjectId,
                ParsimonyAuthoredObjectKind.Allomorph), null,
            new ParsimonyMeasureNumber(1, 1, "allomorphs"),
            new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.RankedOnly, null, "1"),
            FindingDigest, [], "P-test", [], ParsimonyVerification.NotRun);
        var judgment = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject(className, SubjectId)), measureId,
            ParsimonyDispositionKind.Keep, FindingDigest, MeasureCatalog.Find(measureId)!.QueryId!,
            "an allomorph", "Duplicate forms"), "reviewed allomorph");

        var result = Query([judgment], finding);

        Assert.Equal("suppressed", Assert.Single(result.Findings).State);
        Assert.Equal(1, result.SuppressedCount);
    }

    [Fact]
    public void AnIncompatibleContractResurfacesEvenWhenTheDigestMatches()
    {
        var keep = Disposition([], ParsimonyDispositionKind.Keep, "earlier detector", evidence: FindingDigest);
        keep = keep with { Body = Assert.IsType<DispositionJudgment>(keep.Body) with { EvidenceContract = "older-detector/v1" } };

        var result = Query([keep], Finding());

        Assert.Equal("resurfaced", Assert.Single(result.Findings).State);
        Assert.Equal("earlier detector", Assert.Single(result.Findings).Reason);
        Assert.Equal(0, result.SuppressedCount);
        Assert.Equal("resurfaced", Assert.Single(result.History).State);
    }

    [Fact]
    public void RelevantEvidenceChangeResurfacesThePriorReason()
    {
        var old = Disposition([], ParsimonyDispositionKind.Keep, "reviewed before", evidence: "sha256:" + new string('1', 64));
        var candidate = Finding("sha256:" + new string('2', 64));

        var result = Query([old], candidate);

        var row = Assert.Single(result.Findings);
        Assert.Equal("resurfaced", row.State);
        Assert.Equal("reviewed before", row.Reason);
        Assert.Equal(old.RevisionId, row.RevisionId);
        Assert.Equal(1, result.ResurfacedCount);
        Assert.Equal("resurfaced", Assert.Single(result.History).State);
    }

    [Fact]
    public void ReasonOnlyRevisionAndUnrelatedEvidenceLeaveExactKeepSuppressed()
    {
        var old = Disposition([], ParsimonyDispositionKind.Keep, "original reason", evidence: FindingDigest);
        var edited = Disposition([Predecessor(old)], ParsimonyDispositionKind.Keep, "updated reason",
            old.JudgmentId, FindingDigest);

        var result = Query([old, edited], Finding());

        var row = Assert.Single(result.Findings);
        Assert.Equal("suppressed", row.State);
        Assert.Equal("updated reason", row.Reason);
        Assert.Equal(1, result.SuppressedCount);
    }

    [Fact]
    public void ConflictingHeadsStayVisibleAndCannotSuppress()
    {
        var root = Disposition([], ParsimonyDispositionKind.Keep, "first", evidence: FindingDigest);
        var first = Disposition([Predecessor(root)], ParsimonyDispositionKind.Keep, "left", root.JudgmentId,
            FindingDigest);
        var second = Disposition([Predecessor(root)], ParsimonyDispositionKind.Defer, "right", root.JudgmentId,
            FindingDigest);

        var result = Query([root, first, second], Finding());

        Assert.Equal("active", Assert.Single(result.Findings).State);
        Assert.Equal(0, result.SuppressedCount);
        Assert.Equal(1, result.UnresolvedJudgmentCount);
        var heads = Assert.Single(result.Findings).CurrentHeads!;
        Assert.Equal(2, heads.Count);
        Assert.Contains(heads, item => item.ContentDigest == HumanJudgmentCodec.LogicalDigest(first));
        Assert.Contains(heads, item => item.ContentDigest == HumanJudgmentCodec.LogicalDigest(second));
        Assert.All(result.History.Where(item => item.State == "conflict"),
            item => Assert.Equal("conflict", item.State));
    }

    [Fact]
    public void RetractionReturnsTheCandidateToActiveAndKeepsHistory()
    {
        var keep = Disposition([], ParsimonyDispositionKind.Keep, "keep reason", evidence: FindingDigest);
        var retract = NewJudgment(keep.JudgmentId, [Predecessor(keep)], new RetractionJudgment());

        var result = Query([keep, retract], Finding());

        Assert.Equal("active", Assert.Single(result.Findings).State);
        Assert.Equal("retracted", Assert.Single(result.History).State);
    }

    [Fact]
    public void MissingReportKeepsSavedDecisionsVisibleAsEvidenceUnavailable()
    {
        var keep = Disposition([], ParsimonyDispositionKind.Keep, "saved reason", evidence: FindingDigest);

        var result = Query([keep], reportAvailable: false);

        Assert.Empty(result.Findings);
        var history = Assert.Single(result.History);
        Assert.Equal("evidence-unavailable", history.State);
        Assert.Equal("saved reason", history.Reason);
        Assert.Equal(0, result.SuppressedCount);
        Assert.Null(history.ReportId);
        Assert.Null(history.BaselineBundleDigest);
    }

    private static ParsimonyDispositionProjection Query(IReadOnlyList<HumanJudgment> values,
        ParsimonyFinding? finding = null, bool reportAvailable = true)
    {
        var projection = Projection(values);
        return ParsimonyDispositionQuery.Project("bundle/one", "report/one", "sha256:" + new string('b', 64),
            finding is null ? [] : [finding], projection, reportAvailable);
    }

    private static HumanJudgmentLineageProjection Projection(IReadOnlyList<HumanJudgment> values)
    {
        var stored = values.Select(value => new StoredHumanJudgment(value.RevisionId, value,
            HumanJudgmentCodec.LogicalDigest(value), HumanJudgmentCodec.Format(value).Data,
            HumanJudgmentCodec.VisibleId(value.JudgmentId), "Record", [])).ToArray();
        var snapshot = new HumanJudgmentProjectSnapshot(ProjectId, HumanJudgmentFieldCapability.Available,
            "available", stored, [], "sha256:" + new string('a', 64));
        return JudgmentLineageResolver.Resolve(snapshot);
    }

    private static ParsimonyFinding Finding(string evidence = FindingDigest) => new(
        MeasureId + ":item", MeasureId, ParsimonyAxis.Parsimony, ParsimonyTier.Static,
        new ParsimonyFindingAttachment(ParsimonyAttachmentKind.AuthoredObject, SubjectId,
            ParsimonyAuthoredObjectKind.AdhocProhibition), null,
        new ParsimonyMeasureNumber(1, 1, "items"),
        new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.RankedOnly, null, "1"),
        evidence, [], "P-test", [], ParsimonyVerification.NotRun);

    private static ParsimonyEvidenceObject EvidenceReference(Guid objectGuid) =>
        new(ParsimonyEvidenceKinds.Allomorph, objectGuid.ToString("D"));

    private static HumanJudgment Disposition(IReadOnlyList<JudgmentPredecessor> replaces,
        ParsimonyDispositionKind disposition, string? reason, string? judgmentId = null,
        string evidence = FindingDigest) => NewJudgment(judgmentId ?? Id(), replaces,
        new DispositionJudgment(new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, disposition, evidence, MeasureCatalog.Find(MeasureId)!.QueryId!, "sample subject", "Sample measure",
            disposition == ParsimonyDispositionKind.Ask ? "Should this remain active?" : null), reason);

    [Fact]
    public void AgentKeepDeferAndLegacyUnmarkedEntriesGoToSeparateAgentGroup()
    {
        var agentKeep = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Keep, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "agent subject", "Sample measure"), "agent keep", new JudgmentActor(JudgmentActorKind.Agent, "mcp:lane/a/1"));
        var legacyUnmarked = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Defer, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "legacy subject", "Sample measure"), "legacy defer", actor: null);
        var unknownActor = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Keep, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "unknown subject", "Sample measure"), "unknown keep", new JudgmentActor(JudgmentActorKind.Unknown));

        foreach (var judgment in new[] { agentKeep, legacyUnmarked, unknownActor })
        {
            var result = Query([judgment], Finding());
            var row = Assert.Single(result.Findings);
            Assert.Equal("agent-suppressed", row.State);
            Assert.Equal("agent", row.ActorKind);
            Assert.Equal(0, result.SuppressedCount);
            Assert.Equal(1, result.AgentSuppressedCount);
            Assert.Equal("agent-suppressed", Assert.Single(result.History).State);
        }
    }

    [Fact]
    public void PersonRulingAlwaysWinsOverAgentRulingWithoutConflict()
    {
        var agentDefer = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Defer, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "sample subject", "Sample measure"), "agent defer",
            new JudgmentActor(JudgmentActorKind.Agent, "mcp:lane/a/1"));
        var personFix = Disposition([], ParsimonyDispositionKind.Fix, "person fix");

        var result = Query([agentDefer, personFix], Finding());

        var row = Assert.Single(result.Findings);
        Assert.Equal("active", row.State);
        Assert.Equal("fix", row.Disposition);
        Assert.Equal("human", row.ActorKind);
        Assert.Equal(0, result.SuppressedCount);
        Assert.Equal(0, result.AgentSuppressedCount);
        Assert.Equal(0, result.UnresolvedJudgmentCount);
    }

    [Fact]
    public void PersonAndAgentSetAsideCountsNeverMerge()
    {
        var otherId = Id();
        var otherFinding = new ParsimonyFinding(
            MeasureId + ":other", MeasureId, ParsimonyAxis.Parsimony, ParsimonyTier.Static,
            new ParsimonyFindingAttachment(ParsimonyAttachmentKind.AuthoredObject, otherId,
                ParsimonyAuthoredObjectKind.AdhocProhibition), null,
            new ParsimonyMeasureNumber(1, 1, "items"),
            new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.RankedOnly, null, "1"),
            FindingDigest, [], "P-test", [], ParsimonyVerification.NotRun);
        var personKeep = Disposition([], ParsimonyDispositionKind.Keep, "person keep");
        var agentDefer = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", otherId)),
            MeasureId, ParsimonyDispositionKind.Defer, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "other subject", "Sample measure"), "agent defer",
            new JudgmentActor(JudgmentActorKind.Agent, "mcp:lane/a/1"));

        var projection = Projection([personKeep, agentDefer]);
        var result = ParsimonyDispositionQuery.Project("bundle/one", "report/one", "sha256:" + new string('b', 64),
            [Finding(), otherFinding], projection);

        Assert.Equal(1, result.SuppressedCount);
        Assert.Equal(1, result.AgentSuppressedCount);
        Assert.Equal(0, result.ActiveCount);
        Assert.Contains(result.Findings, item => item.State == "suppressed" && item.ActorKind == "human");
        Assert.Contains(result.Findings, item => item.State == "agent-suppressed" && item.ActorKind == "agent");

        var rendered = new System.Text.StringBuilder();
        ParsimonyReportProducer.AppendPresentation(rendered, result, f => f.FindingId, _ => []);
        var text = rendered.ToString();
        Assert.Contains("0 Active, 1 set aside by a person, 1 set aside by an agent, 0 resurfaced, 0 unresolved judgment(s).", text);
        Assert.Contains("Set aside by a person (1):", text);
        Assert.Contains("Set aside by an agent (1):", text);
        Assert.Contains("Agent Ruling (defer).", text);
        Assert.Contains("Reason: person keep", text);
        Assert.Contains("Reason: agent defer", text);
    }

    [Fact]
    public void ConflictingAgentRulingsDoNotOverrideAPersonsRuling()
    {
        var root = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Keep, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "sample subject", "Sample measure"), "agent root", new JudgmentActor(JudgmentActorKind.Agent, "mcp:a"));
        var branch1 = NewJudgment(root.JudgmentId, [Predecessor(root)], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Keep, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "sample subject", "Sample measure"), "branch 1", new JudgmentActor(JudgmentActorKind.Agent, "mcp:a"));
        var branch2 = NewJudgment(root.JudgmentId, [Predecessor(root)], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Defer, FindingDigest, MeasureCatalog.Find(MeasureId)!.QueryId!,
            "sample subject", "Sample measure"), "branch 2", new JudgmentActor(JudgmentActorKind.Agent, "mcp:b"));
        var personKeep = Disposition([], ParsimonyDispositionKind.Keep, "person keep");

        var result = Query([root, branch1, branch2, personKeep], Finding());

        var row = Assert.Single(result.Findings);
        Assert.Equal("suppressed", row.State);
        Assert.Equal("human", row.ActorKind);
        Assert.Equal(1, result.SuppressedCount);
        Assert.Equal(0, result.AgentSuppressedCount);
    }

    [Fact]
    public void NewRelevantEvidenceResurfacesAnAgentRuling()
    {
        var oldAgent = NewJudgment(Id(), [], new DispositionJudgment(
            new ObjectJudgmentSubject(new JudgmentObject("MoAlloAdhocProhib", SubjectId)),
            MeasureId, ParsimonyDispositionKind.Keep, "sha256:" + new string('1', 64),
            MeasureCatalog.Find(MeasureId)!.QueryId!, "sample subject", "Sample measure"), "agent reviewed",
            new JudgmentActor(JudgmentActorKind.Agent, "mcp:lane/a/1"));
        var candidate = Finding("sha256:" + new string('2', 64));

        var result = Query([oldAgent], candidate);

        var row = Assert.Single(result.Findings);
        Assert.Equal("resurfaced", row.State);
        Assert.Equal("agent", row.ActorKind);
        Assert.Equal("agent reviewed", row.Reason);
        Assert.Equal(1, result.ResurfacedCount);
        Assert.Equal(0, result.AgentSuppressedCount);
    }

    private static HumanJudgment NewJudgment(string judgmentId, IReadOnlyList<JudgmentPredecessor> replaces,
        HumanJudgmentBody body, string? reason = null) =>
        NewJudgment(judgmentId, replaces, body, reason, new JudgmentActor(JudgmentActorKind.Human, "cli:person"));

    private static HumanJudgment NewJudgment(string judgmentId, IReadOnlyList<JudgmentPredecessor> replaces,
        HumanJudgmentBody body, string? reason, JudgmentActor? actor) =>
        new(ProjectId, judgmentId, Id(), replaces, body, reason, actor);

    private static JudgmentPredecessor Predecessor(HumanJudgment judgment) =>
        new(judgment.RevisionId, HumanJudgmentCodec.LogicalDigest(judgment));

    private const string FindingDigest = "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";
    private static string Id() => CanonicalId.FromGuid(Guid.NewGuid()).Value;
}
