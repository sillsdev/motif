using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheTestCollection.Name)]
public sealed class Wave3bDiagnosticsIntegrationTests(PristineProjectFixture pristine)
{
    [Fact]
    public async Task TrialReviewPublisherPersistsUnsegmentableAtAndReadsCandidateCacheForEchoesAndGraphemes()
    {
        var root = MachineScope.UniqueScratch("motif-w3b-pub-");
        Directory.CreateDirectory(root);
        try
        {
            // Baseline project: no echoing entry, no "e"/"ˁ" PhCodes.
            string baselineFwdata;
            using (var baselineCache = pristine.NewScratch())
            {
                new FwDataProjectLoader().SavePrivate(baselineCache);
                baselineFwdata = baselineCache.ProjectId.Path;
            }

            // Candidate project: adds lowercase echoing entry "geavah"/"geavah" and PhCodes "e" and "ˁ" (without "eˁ").
            string entryId = "", formId = "", msaId = "", rawFormGuid = "", rawMsaGuid = "", candidateFwdata;
            using (var candidateCache = pristine.NewScratch())
            {
                NonUndoableUnitOfWorkHelper.Do(candidateCache.ActionHandlerAccessor, () =>
                {
                    var entry = candidateCache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                    var lexeme = candidateCache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = lexeme;
                    lexeme.Form.set_String(candidateCache.DefaultVernWs, TsStringUtils.MakeString("geavah", candidateCache.DefaultVernWs));
                    var msa = candidateCache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    var sense = candidateCache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(sense);
                    sense.Gloss.set_String(candidateCache.DefaultAnalWs, TsStringUtils.MakeString("geavah", candidateCache.DefaultAnalWs));
                    sense.MorphoSyntaxAnalysisRA = msa;

                    var phData = candidateCache.LangProject.PhonologicalDataOA;
                    var phSet = phData.PhonemeSetsOS.FirstOrDefault()
                        ?? candidateCache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                    if (!phData.PhonemeSetsOS.Contains(phSet)) phData.PhonemeSetsOS.Add(phSet);
                    var phoneme = candidateCache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
                    phSet.PhonemesOC.Add(phoneme);
                    var codeE = candidateCache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                    phoneme.CodesOS.Add(codeE);
                    codeE.Representation.set_String(candidateCache.DefaultVernWs, TsStringUtils.MakeString("e", candidateCache.DefaultVernWs));
                    var codeMod = candidateCache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                    phoneme.CodesOS.Add(codeMod);
                    codeMod.Representation.set_String(candidateCache.DefaultVernWs, TsStringUtils.MakeString("ˁ", candidateCache.DefaultVernWs));

                    entryId = CanonicalId.FromGuid(entry.Guid).Value;
                    formId = CanonicalId.FromGuid(lexeme.Guid).Value;
                    msaId = CanonicalId.FromGuid(msa.Guid).Value;
                    rawFormGuid = lexeme.Guid.ToString("D");
                    rawMsaGuid = msa.Guid.ToString("D");
                });
                new FwDataProjectLoader().SavePrivate(candidateCache);
                candidateFwdata = candidateCache.ProjectId.Path;
            }

            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(baselineFwdata, "project"), MotifSchema.CurrentSchema, new Version(1, 0));
            var proposal = CanonicalId.Mint("proposal/").Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, $digest, 'proposed');";
                command.Parameters.AddWithValue("$id", proposal);
                command.Parameters.AddWithValue("$digest", "sha256:" + new string('0', 64));
                command.ExecuteNonQuery();
            }
            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new Dictionary<string, string>(),
                proposalId = proposal,
                operations = Array.Empty<object>(),
            }, MotifJson.CreateOptions());
            var intentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson));
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE Proposals SET CurrentIntentDigest = $digest WHERE ProposalId = $id;";
                command.Parameters.AddWithValue("$digest", intentDigest);
                command.Parameters.AddWithValue("$id", proposal);
                command.ExecuteNonQuery();
            }

            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var planned = new List<ReviewPlannedCase>
            {
                new("c/0", "k/0", "geavah", "ws", null, [], []),
                new("c/1", "k/1", "eˁa", "ws", null, [], []),
            };
            var inputs = new FrozenReviewInputs("project", proposal, "scope", "manifest", null, [], [], planned);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline, BaselineFile = baselineFwdata });

            var sig = new ReadingSignature([new ReadingMorpheme(entryId, null, [], ReadingSenseStatus.Unresolved, msaId, formId, null, true, null, [])]);
            var parsedAfter = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "geavah", 0, false, false, false,
                [new ParseAnalysis([new ParseMorph(rawFormGuid, rawMsaGuid, null, null)]) { Signature = sig, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] }], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            var unparsedBefore = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "geavah", 0, false, false, false, [], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion };
            var invalidAfter = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "eˁa", 0, false, false, true, [], [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion, UnsegmentableAt = new UnsegmentablePosition(1, 1) };

            var repo = new AssessmentRepository(database);
            var beforeId = "assessment/" + Guid.NewGuid().ToString("N");
            var afterId = "assessment/" + Guid.NewGuid().ToString("N");
            repo.Record(new NewAssessmentRecord(beforeId, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(Selection.Create("scope", ["geavah", "eˁa"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([
                    new AssessedWord("geavah", WordOutcome.NoAnalysis.ToStoredOutcome(), []) { Morphology = unparsedBefore },
                    new AssessedWord("eˁa", "analysed", []) { Morphology = unparsedBefore with { Word = "eˁa" } },
                ], null)));
            repo.Record(new NewAssessmentRecord(afterId, null, null, "pangloss", "Coverage", "{}",
                "scope", new AssessmentSubject.Words(Selection.Create("scope", ["geavah", "eˁa"]), "none", "1"),
                JsonSerializer.Serialize(baseline, MotifJson.CreateOptions()), null, null, "grammar", null, null, null,
                new AssessmentRecordMaterial.Words([
                    new AssessedWord("geavah", "analysed", []) { Morphology = parsedAfter },
                    new AssessedWord("eˁa", "skipped", []) { Morphology = invalidAfter },
                ], null)));

            // Verify UnsegmentableAt survived WordLayers round-trip.
            var roundTripped = repo.ReadWords(afterId, new HashSet<string>(StringComparer.Ordinal) { "eˁa" });
            Assert.Equal(new UnsegmentablePosition(1, 1), Assert.Single(roundTripped).Morphology!.UnsegmentableAt);

            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                ReviewBaselines = [new ReviewBaselinePartition("ws", ["c/0", "c/1"], [beforeId])],
            };
            new JobRepository(database).RecordInterrupted("job/w3b-pub", "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
                JsonSerializer.Serialize(new
                {
                    assessmentIds = new[] { afterId },
                    reviewAfter = new[] { new ReviewAfterPartition("ws", ["c/0", "c/1"], [afterId]) },
                }, MotifJson.CreateOptions()),
                "2026-01-01T00:00:00Z", JobStatus.Failed);

            var publisher = new TrialReviewPublisher(database) { CandidateFile = candidateFwdata };
            var reportId = await publisher.PublishAsync(new ReviewPublishRequest("job/w3b-pub"), CancellationToken.None);
            var report = new ReviewReportRepository(database).ReadManifest(reportId)!.Summary;

            Assert.NotNull(report.Unsegmentable);
            var cause = Assert.Single(report.Unsegmentable.Causes);
            Assert.Equal("eˁ", cause.Label);
            Assert.Equal(UnsegmentableKind.UnmappedSequence, cause.Kind);

            Assert.NotNull(report.ChangeFacts?.SurfaceEchoes);
            Assert.Equal(1, report.ChangeFacts.SurfaceEchoes.StemEchoSenses);
            Assert.Equal(1, report.ChangeFacts.SurfaceEchoes.NewlyReadEchoWords);
            Assert.Null(report.ChangeFacts.SurfaceEchoes.EchoWordTypes);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void CheckDiagnosticsAppliesLowercaseFallbackAndExcludesTimedOutBeforeFromNewlyRead()
    {
        using var cache = pristine.NewScratch();
        ILexEntry entry = null!;
        IMoStemAllomorph lexeme = null!;
        IMoStemMsa msa = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            lexeme = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("geavah", cache.DefaultVernWs));
            msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("geavah", cache.DefaultAnalWs));
            sense.MorphoSyntaxAnalysisRA = msa;
        });

        var formGuid = lexeme.Guid.ToString("D");
        var msaGuid = msa.Guid.ToString("D");
        var analysis = new ParseAnalysis([new ParseMorph(formGuid, msaGuid, null, null)]);
        var lowerParsed = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "geavah", 0, false, false, false, [analysis], []);
        var timedOutBefore = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "timed", 0, false, true, false, [], []);
        var unparsedUpper = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "Geavah", 0, false, false, false, [], []);

        var casing = LowercasePass.ForTag("en");
        var before = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["Geavah"] = new([], null, null) { Evidence = unparsedUpper },
            ["geavah"] = new([new CheckCommand.Reading("k", "geavah:geavah", "", analysis)], null, null) { Evidence = lowerParsed },
            ["timed"] = new([], "timed-out", null) { Evidence = timedOutBefore },
        };
        var after = new Dictionary<string, CheckCommand.Answer>(StringComparer.Ordinal)
        {
            ["Geavah"] = new([], null, null) { Evidence = unparsedUpper },
            ["geavah"] = new([new CheckCommand.Reading("k", "geavah:geavah", "", analysis)], null, null) { Evidence = lowerParsed },
            ["timed"] = new([new CheckCommand.Reading("k", "geavah:geavah", "", analysis)], null, null) { Evidence = lowerParsed with { Word = "timed" } },
        };
        var assertion = new ReviewAssertion("a1", "d",
            new ApprovedMorphology([new ApprovedMorph(formGuid, msaGuid, null, [])]),
            ReferenceAuthority.Human, "actor", "rev", Approved: true, WholeWordNegative: false, Eligible: true, []);
        var cases = new[] { new ReviewPlannedCase("c/0", "k/0", "Geavah", "en", null, [], [assertion]) };

        var (approved, echoes, _) = CheckCommand.ComputeCheckDiagnostics(
            cache, ["Geavah", "timed"], cases, casing, before, after, usesByWord: null);

        Assert.NotNull(approved?.Person);
        Assert.Equal(1, approved.Person.BeforeExactMatched);
        Assert.Equal(1, approved.Person.AfterExactMatched);
        Assert.Null(echoes);
    }

    [Fact]
    public void ShortPageLinesPreservesDecimalsWhenTruncatingAndShowsAgentMismatches()
    {
        var lines = new[]
        {
            "Approved (person): exact 1/10 -> 2/10 (root 1/10 -> 2/10); 1.50 -> 1.60 readings/word.",
            "Second line that also overflows (5 uses).",
        };
        var capped = ShortPageLines.OneScreen(lines, ShortPageLines.MostLines - 1);
        var merged = Assert.Single(capped);
        Assert.Contains("1.50 -> 1.60 readings/word", merged);

        var agentOnly = new ApprovedAnalysisSummary(
            Person: null,
            Agent: new ApprovedAuthorityTotals(2, 0, 1, 0, 1, 2, 2, 1.0, 1.0, 1,
                [new ApprovedMatchMismatch("beta", 12, 1, 1, false)]));
        var formatted = ShortPageLines.ApprovedMatchLines(agentOnly);
        Assert.Contains(formatted, line => line.StartsWith("Not as approved (agent, top): \"beta\"", StringComparison.Ordinal));
    }
}
