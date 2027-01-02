using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Saved Trial rows list <c>senseCandidates</c> in the entry's sense order while keeping reading identity canonical.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class TrialRowsSenseOrderTests(PristineProjectFixture pristine)
{
    [Fact]
    public void SavedTrialRowsOrderSenseCandidatesByEntryOrderIncludingSubsenses()
    {
        var root = MachineScope.UniqueScratch("motif-trial-sense-order-");
        try
        {
            Directory.CreateDirectory(root);
            string project;
            string entryId;
            string msaId;
            string formId;
            string firstSenseId;
            string subSenseId;
            string secondSenseId;

            using (var cache = pristine.NewScratch())
            {
                project = cache.ProjectId.Path;
                ILexEntry entry = null!;
                IMoStemAllomorph form = null!;
                IMoStemMsa msa = null!;
                ILexSense senseA = null!;
                ILexSense senseB = null!;
                ILexSense sub = null!;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var services = cache.ServiceLocator;
                    entry = services.GetInstance<ILexEntryFactory>().Create();
                    form = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = form;
                    form.Form.set_String(cache.DefaultVernWs, "sensed");
                    msa = services.GetInstance<IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    senseA = services.GetInstance<ILexSenseFactory>().Create();
                    senseB = services.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(senseA);
                    entry.SensesOS.Add(senseB);
                    // Put the larger canonical id first so entry order disagrees with id order.
                    if (string.CompareOrdinal(CanonicalId.FromGuid(senseA.Guid).Value, CanonicalId.FromGuid(senseB.Guid).Value) < 0)
                    {
                        entry.SensesOS.Remove(senseB);
                        entry.SensesOS.Insert(0, senseB);
                        (senseA, senseB) = (senseB, senseA);
                    }
                    sub = services.GetInstance<ILexSenseFactory>().Create();
                    senseA.SensesOS.Add(sub);
                    senseA.MorphoSyntaxAnalysisRA = msa;
                    sub.MorphoSyntaxAnalysisRA = msa;
                    senseB.MorphoSyntaxAnalysisRA = msa;
                    senseA.Gloss.set_String(cache.DefaultAnalWs, "first");
                    sub.Gloss.set_String(cache.DefaultAnalWs, "first.sub");
                    senseB.Gloss.set_String(cache.DefaultAnalWs, "second");
                });
                new FwDataProjectLoader().SavePrivate(cache);
                entryId = CanonicalId.FromGuid(entry.Guid).Value;
                msaId = CanonicalId.FromGuid(msa.Guid).Value;
                formId = CanonicalId.FromGuid(form.Guid).Value;
                firstSenseId = CanonicalId.FromGuid(senseA.Guid).Value;
                subSenseId = CanonicalId.FromGuid(sub.Guid).Value;
                secondSenseId = CanonicalId.FromGuid(senseB.Guid).Value;
            }

            Assert.True(string.CompareOrdinal(firstSenseId, secondSenseId) > 0);
            var expectedOrder = new[] { firstSenseId, subSenseId, secondSenseId };

            var signature = new ReadingSignature([
                new ReadingMorpheme(entryId, null, [.. expectedOrder], ReadingSenseStatus.Ambiguous,
                    msaId, formId, null, IsStem: true, null, []),
            ]);
            // Canonical identity stays sorted by id.
            Assert.Equal(expectedOrder.Order(StringComparer.Ordinal), signature.Morphemes[0].SenseCandidates);

            var reading = new ParseAnalysis([new ParseMorph(
                CanonicalId.Parse(formId).ToGuid().ToString("D"),
                CanonicalId.Parse(msaId).ToGuid().ToString("D"), null, null)])
            {
                Signature = signature,
                MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
            };
            var word = new AssessedWord("sensed", "analysed", [], 5)
            {
                Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "sensed", 0, false, false,
                    false, [reading], []) { SchemaVersion = ParseMorphEvidence.SchemaVersion },
            };
            var proposal = "";
            var setup = ProjectStoreCommand.Run<string>(project, MotifProductVersion.CurrentText, (database, located) =>
            {
                proposal = ProposalCompareExports.AddTrial(database, located,
                    [new ProposalCompareExports.FormSpec("sensed", [], [], "ws") { Rows = (word, word) }],
                    jobId: "job/sense-order");
                ProposalCompareExports.RecordCurrentBaseline(database, located);
                return CommandOutcome<string>.Success("");
            });
            Assert.True(setup.Succeeded, setup.Refusal?.Message);

            var outPath = Path.Combine(root, "rows.jsonl");
            var exported = TrialReportRowsExport.Write(project,
                new ReviewReadRequest("project", proposal, "job/sense-order", null),
                outPath, new TrialRowsSelection(Report: false, Rows: true), TestActors.Person);
            Assert.True(exported.Succeeded, exported.Refusal?.Message);

            var witness = File.ReadLines(outPath)
                .Select(line => JsonNode.Parse(line)!.AsObject())
                .Single(node => node["kind"]!.GetValue<string>() == "witness");
            var readingNode = witness["row"]!["expandedForms"]![0]!["before"]!["readings"]![0]!;
            Assert.Equal(signature.Id, readingNode["id"]!.GetValue<string>());
            var candidates = readingNode["signature"]!["morphemes"]![0]!["senseCandidates"]!
                .AsArray().Select(item => item!.GetValue<string>()).ToArray();
            Assert.Equal(expectedOrder, candidates);
            Assert.Equal(firstSenseId, candidates[0]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
