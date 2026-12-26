using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Retirement;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Retirement;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class CombinedRetirementDiagnosticsTests
{
    [Fact]
    public void EachBundleCoveredByItsOwnRetirementLeavesNothingUnresolved()
    {
        var footprint = Footprint(Bundle(form: 10, bundle: 20), Bundle(form: 11, bundle: 21));

        var combined = RetirementReviewProjectionAssembler.CombineDiagnostics(footprint,
            Intent(Retirement(form: 10, bundle: 20), Retirement(form: 11, bundle: 21)));

        Assert.Empty(combined.UnresolvedReferences);
        Assert.Equal(0, combined.UnresolvedApprovedAnalyses);
    }

    [Fact]
    public void ABundleNoRetirementCoversStaysUnresolved()
    {
        var uncovered = Bundle(form: 11, bundle: 21);
        var footprint = Footprint(Bundle(form: 10, bundle: 20), uncovered);

        var combined = RetirementReviewProjectionAssembler.CombineDiagnostics(footprint,
            Intent(Retirement(form: 10, bundle: 20), Retirement(form: 11, bundle: 99)));

        Assert.Equal([uncovered], combined.UnresolvedReferences);
        Assert.Equal(1, combined.UnresolvedApprovedAnalyses);
    }

    [Fact]
    public void FindBoundFindingRefusesAPreChangeEvidenceRefsReportWithRerunGuidance()
    {
        var root = MachineScope.UniqueScratch("motif-retire-legacy-");
        Directory.CreateDirectory(root);
        try
        {
            var fwData = Path.Combine(root, "project.fwdata");
            File.WriteAllText(fwData, "marker");
            var project = new ProjectLocator(fwData, "project");
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "motif.db"), project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            var reportId = CanonicalId.Mint("report/");
            var opId = CanonicalId.Mint("op/");
            var token = new BaselineToken("project", "sha256:" + new string('1', 64), "1",
                "2026-10-13T00:00:00Z", "sha256:" + new string('2', 64));
            var inputs = new ParsimonyReportInputs("bundle/1", token, "baseline", null, "model/1",
                new ParsimonyArtifactDigest(1, new string('3', 64)),
                new ParsimonyArtifactDigest(1, new string('4', 64)), null, null, []);
            var finding = new ParsimonyFinding("P-allo-duplicate-form:group", "P-allo-duplicate-form",
                ParsimonyAxis.Parsimony, ParsimonyTier.Static,
                new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group, "entry/e/duplicate-forms/d",
                    GroupKind: ParsimonyGroupKind.AllomorphDuplicateForms),
                "entry/e", new ParsimonyMeasureNumber(1, 2, "allomorphs"),
                new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.GreaterThan, 0, "1"),
                "sha256:" + new string('a', 64), [], "guide:parsimony/recipes/p-allo-duplicate-form", [],
                ParsimonyVerification.NotRun);
            var response = new ParsimonyReportResponse(reportId.Value, inputs, [finding], "text")
            {
                Notes = [],
                JoinQuality = new ParsimonyJoinQuality("project-approved", true, 0, 0, 0, 0, 0, 0, 0,
                    null, null, null, null, null),
            };
            var node = JsonSerializer.SerializeToNode(response, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
                .AsObject();
            var jsonFinding = node["findings"]![0]!.AsObject();
            jsonFinding.Remove("evidenceObjects");
            jsonFinding["evidenceRefs"] = new JsonArray();
            new ReportRepository(database).Save(new ReportRecord(reportId.Value, null, null,
                node.ToJsonString(), "{}", "parsimony", "text"));

            var draft = new DraftDocument();
            draft.Operations.Add(new DraftOperation { OperationId = opId.Value });
            var provenance = JsonSerializer.SerializeToElement(new
            {
                composer = "RecordParsimonyDisposition",
                operationIds = new[] { opId.Value },
                input = new
                {
                    recordTypeId = CanonicalId.Mint("rectype/").Value,
                    measureId = "P-allo-duplicate-form",
                    subject = new
                    {
                        kind = "computed-group",
                        measureId = "P-allo-duplicate-form",
                        role = "duplicate-pair",
                        members = new[]
                        {
                            new { @class = "MoStemAllomorph", id = Text(11) },
                            new { @class = "MoStemAllomorph", id = Text(12) },
                        },
                    },
                    disposition = "fix",
                    evidenceDigest = "sha256:" + new string('a', 64),
                    evidenceContract = MeasureCatalog.Find("P-allo-duplicate-form")!.QueryId!,
                    subjectCaption = "duplicate pair",
                    measureCaption = "Duplicate forms",
                    reportId = reportId.Value,
                },
            });
            draft.ComposerProvenance.Add(provenance);

            var error = Assert.Throws<InvalidDataException>(() =>
                RetirementReviewProjectionAssembler.FindBoundFinding(database, draft));
            Assert.Contains(ParsimonyCommands.DamagedReportGuidance, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static AllomorphReference Bundle(int form, int bundle) => new(Id(form), Id(bundle), "WfiMorphBundle",
        "WfiMorphBundle", "Morph", null, "bundle-morph", "rel", "atomic", false, Id(bundle), Id(30 + bundle),
        Id(60 + bundle), Id(8), null, "approved", null, null, null);

    private static AllomorphReferenceFootprint Footprint(params AllomorphReference[] references)
    {
        var digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        return new AllomorphReferenceFootprint(digest, digest, [], references, [], [], [], [],
            new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                new Dictionary<string, int>(StringComparer.Ordinal)), digest);
    }

    private static RetireAllomorphIntent Retirement(int form, int bundle)
    {
        var replacement = Identity(form + 100);
        return new RetireAllomorphIntent(Text(1), AllomorphRetirementScope.Affix, [Identity(form)],
            [new(Text(form), Text(8), null, "whole", replacement)],
            [new(Text(bundle), Text(30 + bundle), Text(60 + bundle), Text(form), Text(8), null, "whole")], []);
    }

    private static ReplaceListedAllomorphsWithRuleIntent Intent(params RetireAllomorphIntent[] retirements) =>
        new(new("create", Text(2), "V", "V", [], null),
            new(Text(3), "rule", [], [], [], [], new("first", null), true), retirements, []);

    private static AllomorphIdentity Identity(int value) =>
        new(Text(value), Text(1), "MoAffixAllomorph", "location", "position", "sha256:" + new string('b', 64), null);

    private static string Text(int value) => CanonicalId.FromGuid(Id(value)).Value;

    private static Guid Id(int value) => Guid.Parse($"00000000-0000-0000-0000-{value:D12}");
}
