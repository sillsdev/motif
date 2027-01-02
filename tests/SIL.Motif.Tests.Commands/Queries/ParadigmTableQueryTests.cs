using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Tests for <see cref="ParadigmTableQuery"/> over stored and assessed analyses.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
[Trait("MotifTestLevel", "Integration")]
public sealed class ParadigmTableQueryTests(PristineProjectFixture pristine)
{
    private sealed record SeededParadigm(
        Guid WalkEntryGuid,
        Guid WalkStemAllomorphGuid,
        Guid WalkStemMsaGuid,
        Guid WalkAlternateAllomorphGuid,
        Guid EmptyEntryGuid,
        Guid AmbiguousEntryAGuid,
        Guid AmbiguousEntryBGuid,
        Guid PastAffixFormGuid,
        Guid PastAffixMsaGuid,
        Guid BareAffixFormGuid,
        Guid BareAffixMsaGuid,
        Guid InflTypeGuid,
        Guid ApprovedPastAnalysisGuid);

    private static SeededParadigm Seed(string file)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, lease);
        SeededParadigm seeded = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analWs = cache.DefaultAnalWs;
            var vernWs = cache.DefaultVernWs;
            var morphTypes = cache.LangProject.LexDbOA.MorphTypesOA;
            var stemType = morphTypes.PossibilitiesOS.OfType<IMoMorphType>()
                .First(item => item.Guid == MoMorphTypeTags.kguidMorphStem);
            var suffixType = morphTypes.PossibilitiesOS.OfType<IMoMorphType>()
                .First(item => item.Guid == MoMorphTypeTags.kguidMorphSuffix);

            var verbPos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(verbPos);
            verbPos.Name.set_String(analWs, TsStringUtils.MakeString("Verb", analWs));
            verbPos.Abbreviation.set_String(analWs, TsStringUtils.MakeString("v", analWs));

            var tenseSlot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
            verbPos.AffixSlotsOC.Add(tenseSlot);
            tenseSlot.Name.set_String(analWs, TsStringUtils.MakeString("Tense", analWs));

            var featSys = cache.LangProject.MsFeatureSystemOA;
            var tenseFeat = services.GetInstance<IFsClosedFeatureFactory>().Create();
            featSys.FeaturesOC.Add(tenseFeat);
            tenseFeat.Name.set_String(analWs, TsStringUtils.MakeString("Tense", analWs));
            tenseFeat.Abbreviation.set_String(analWs, TsStringUtils.MakeString("Tns", analWs));

            var pastVal = services.GetInstance<IFsSymFeatValFactory>().Create();
            tenseFeat.ValuesOC.Add(pastVal);
            pastVal.Name.set_String(analWs, TsStringUtils.MakeString("Past", analWs));
            pastVal.Abbreviation.set_String(analWs, TsStringUtils.MakeString("PST", analWs));

            var progVal = services.GetInstance<IFsSymFeatValFactory>().Create();
            tenseFeat.ValuesOC.Add(progVal);
            progVal.Name.set_String(analWs, TsStringUtils.MakeString("Progressive", analWs));
            progVal.Abbreviation.set_String(analWs, TsStringUtils.MakeString("PROG", analWs));

            (ILexEntry Entry, IMoStemAllomorph Form, IMoStemMsa Msa) MakeVerb(string form, string gloss, int homograph = 0)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = stemType;
                lexeme.Form.set_String(vernWs, TsStringUtils.MakeString(form, vernWs));
                if (homograph > 0) entry.HomographNumber = homograph;
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = verbPos;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.MorphoSyntaxAnalysisRA = msa;
                sense.Gloss.set_String(analWs, TsStringUtils.MakeString(gloss, analWs));
                return (entry, lexeme, msa);
            }

            var (walk, walkForm, walkMsa) = MakeVerb("walk", "walk");
            var walkAlt = services.GetInstance<IMoStemAllomorphFactory>().Create();
            walk.AlternateFormsOS.Add(walkAlt);
            walkAlt.MorphTypeRA = stemType;
            walkAlt.Form.set_String(vernWs, TsStringUtils.MakeString("wolk", vernWs));

            var (emptyEntry, _, _) = MakeVerb("sleep", "sleep");
            var (ambigA, _, _) = MakeVerb("bank", "river", homograph: 0);
            var (ambigB, _, _) = MakeVerb("bank", "money", homograph: 0);

            var pastEntry = services.GetInstance<ILexEntryFactory>().Create();
            var pastForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            pastEntry.LexemeFormOA = pastForm;
            pastForm.MorphTypeRA = suffixType;
            pastForm.Form.set_String(vernWs, TsStringUtils.MakeString("ed", vernWs));
            var pastMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            pastEntry.MorphoSyntaxAnalysesOC.Add(pastMsa);
            pastMsa.PartOfSpeechRA = verbPos;
            pastMsa.SlotsRC.Add(tenseSlot);
            var pastFs = services.GetInstance<IFsFeatStrucFactory>().Create();
            pastMsa.InflFeatsOA = pastFs;
            var pastSpec = services.GetInstance<IFsClosedValueFactory>().Create();
            pastFs.FeatureSpecsOC.Add(pastSpec);
            pastSpec.FeatureRA = tenseFeat;
            pastSpec.ValueRA = pastVal;
            var pastSense = services.GetInstance<ILexSenseFactory>().Create();
            pastEntry.SensesOS.Add(pastSense);
            pastSense.MorphoSyntaxAnalysisRA = pastMsa;
            pastSense.Gloss.set_String(analWs, TsStringUtils.MakeString("PST", analWs));

            var bareEntry = services.GetInstance<ILexEntryFactory>().Create();
            var bareForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            bareEntry.LexemeFormOA = bareForm;
            bareForm.MorphTypeRA = suffixType;
            bareForm.Form.set_String(vernWs, TsStringUtils.MakeString("s", vernWs));
            var bareMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            bareEntry.MorphoSyntaxAnalysesOC.Add(bareMsa);
            bareMsa.PartOfSpeechRA = verbPos;
            var bareSense = services.GetInstance<ILexSenseFactory>().Create();
            bareEntry.SensesOS.Add(bareSense);
            bareSense.MorphoSyntaxAnalysisRA = bareMsa;
            bareSense.Gloss.set_String(analWs, TsStringUtils.MakeString("3SG", analWs));

            var inflType = services.GetInstance<ILexEntryInflTypeFactory>().Create();
            cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
            inflType.Name.set_String(analWs, TsStringUtils.MakeString("Progressive", analWs));
            inflType.Abbreviation.set_String(analWs, TsStringUtils.MakeString("prog", analWs));
            inflType.SlotsRC.Add(tenseSlot);
            var progFs = services.GetInstance<IFsFeatStrucFactory>().Create();
            inflType.InflFeatsOA = progFs;
            var progSpec = services.GetInstance<IFsClosedValueFactory>().Create();
            progFs.FeatureSpecsOC.Add(progSpec);
            progSpec.FeatureRA = tenseFeat;
            progSpec.ValueRA = progVal;

            IWfiAnalysis AddWordAnalysis(
                string surface,
                bool approve,
                bool disapprove,
                params (IMoForm Form, IMoMorphSynAnalysis Msa, ILexEntryInflType? InflType)[] morphs)
            {
                var wf = services.GetInstance<IWfiWordformFactory>().Create();
                wf.Form.set_String(vernWs, TsStringUtils.MakeString(surface, vernWs));
                var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                wf.AnalysesOC.Add(analysis);
                foreach (var (mForm, mMsa, mInfl) in morphs)
                {
                    var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
                    analysis.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = mForm;
                    bundle.MsaRA = mMsa;
                    if (mInfl is not null) bundle.InflTypeRA = mInfl;
                }
                if (approve || disapprove)
                {
                    var userAgent = cache.LangProject.DefaultUserAgent;
                    analysis.SetAgentOpinion(userAgent, approve ? Opinions.approves : Opinions.disapproves);
                }
                return analysis;
            }

            AddWordAnalysis("walk", approve: true, disapprove: false, (walkForm, walkMsa, null));
            var approvedPast = AddWordAnalysis("walked", approve: true, disapprove: false,
                (walkForm, walkMsa, null), (pastForm, pastMsa, null));
            AddWordAnalysis("wolked", approve: false, disapprove: true,
                (walkAlt, walkMsa, null), (pastForm, pastMsa, null));
            AddWordAnalysis("walks", approve: false, disapprove: false,
                (walkForm, walkMsa, null), (bareForm, bareMsa, null));
            AddWordAnalysis("walking", approve: true, disapprove: false,
                (walkForm, walkMsa, inflType));

            seeded = new SeededParadigm(
                walk.Guid, walkForm.Guid, walkMsa.Guid, walkAlt.Guid,
                emptyEntry.Guid, ambigA.Guid, ambigB.Guid,
                pastForm.Guid, pastMsa.Guid, bareForm.Guid, bareMsa.Guid,
                inflType.Guid, approvedPast.Guid);
        });
        loader.Save(cache);
        return seeded;
    }

    [Fact]
    public void StoredAnalysesGroupFormsIntoFeatureAffixAndBareCells()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var lemmaId = CanonicalId.FromGuid(seeded.WalkEntryGuid).Value;

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, lemmaId, At: "file:" + fwDataPath),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var table = outcome.Value!;
        Assert.Equal(lemmaId, table.LemmaId);
        Assert.Equal("Verb", table.Category);
        Assert.Equal(ParadigmTableQuery.StoredSource, table.Source);
        Assert.Equal(4, table.CellCount);
        Assert.Equal(5, table.FormCount);

        var bare = Assert.Single(table.Cells, cell => cell.Cell == "bare");
        Assert.Equal(["walk"], bare.Forms);
        Assert.Equal(ReadingGrade.Approved, bare.Attested[0].Opinion);

        var past = Assert.Single(table.Cells, cell => cell.Cell == "[Tns:PST]");
        Assert.Equal(["Tns:PST"], past.Features);
        Assert.Equal(["Tense"], past.Slots);
        Assert.Equal(["walked", "wolked"], past.Forms);
        Assert.Contains(past.Attested, item => item.Form == "walked" && item.Opinion == ReadingGrade.Approved && item.Allomorph == "walk");
        Assert.Contains(past.Attested, item => item.Form == "wolked" && item.Opinion == ReadingGrade.Disapproved && item.Allomorph == "wolk");
        Assert.Contains(past.Attested, item => item.AnalysisId == CanonicalId.FromGuid(seeded.ApprovedPastAnalysisGuid).Value);

        var affixFallback = Assert.Single(table.Cells, cell => cell.Cell == "3SG");
        Assert.Equal(["walks"], affixFallback.Forms);
        Assert.Equal(ReadingGrade.Candidate, affixFallback.Attested[0].Opinion);

        var prog = Assert.Single(table.Cells, cell => cell.Cell == "[Tns:PROG]");
        Assert.Equal(["walking"], prog.Forms);
        Assert.Equal(["Tense"], prog.Slots);
    }

    [Fact]
    public void ApprovedModeFiltersOutCandidateAndDisapprovedAnalyses()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var lemmaId = CanonicalId.FromGuid(seeded.WalkEntryGuid).Value;

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, lemmaId, At: "file:" + fwDataPath, Analysis: ParadigmTableQuery.ApprovedSource),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var table = outcome.Value!;
        Assert.Equal(ParadigmTableQuery.ApprovedSource, table.Source);
        Assert.Equal(3, table.CellCount);
        Assert.DoesNotContain(table.Cells, cell => cell.Cell == "3SG");
        var past = Assert.Single(table.Cells, cell => cell.Cell == "[Tns:PST]");
        Assert.Equal(["walked"], past.Forms);
        Assert.All(table.Cells.SelectMany(cell => cell.Attested), item => Assert.Equal(ReadingGrade.Approved, item.Opinion));
    }

    [Fact]
    public void AssessmentReadingsBuildParadigmCellsWithoutStoredWordforms()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadPrivateCache(fwDataPath);
        var lemma = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(seeded.WalkEntryGuid);

        var assessed = new[]
        {
            new AssessedWord("walked", "parsed", []),
            new AssessedWord("walking", "parsed", [])
            {
                Morphology = new ParseWordEvidence("pangloss.parse-analysis", 0, "walking", 1, false, false, false,
                [
                    new ParseAnalysis(
                    [
                        new ParseMorph(seeded.WalkStemAllomorphGuid.ToString("D"), seeded.WalkStemMsaGuid.ToString("D"), seeded.InflTypeGuid.ToString("D"), null),
                    ]),
                ], []),
            },
            new AssessedWord("walked", "parsed", [])
            {
                Morphology = new ParseWordEvidence("pangloss.parse-analysis", 1, "walked", 1, false, false, false,
                [
                    new ParseAnalysis(
                    [
                        new ParseMorph(seeded.WalkStemAllomorphGuid.ToString("D"), seeded.WalkStemMsaGuid.ToString("D"), null, null),
                        new ParseMorph(seeded.PastAffixFormGuid.ToString("D"), seeded.PastAffixMsaGuid.ToString("D"), null, null),
                    ]),
                ], []),
            },
        };

        var table = ParadigmTableQuery.BuildFromAssessment(cache, lemma, assessed, "assessment:a-1");

        Assert.Equal("assessment:a-1", table.Source);
        Assert.Equal(2, table.CellCount);
        Assert.Equal(2, table.FormCount);
        var past = Assert.Single(table.Cells, cell => cell.Cell == "[Tns:PST]");
        Assert.Equal(["walked"], past.Forms);
        Assert.Equal("parsed", past.Attested[0].Opinion);
        Assert.Null(past.Attested[0].AnalysisId);
    }

    [Fact]
    public void EmptyLemmaReturnsEmptyCellsWithoutError()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var emptyId = CanonicalId.FromGuid(seeded.EmptyEntryGuid).Value;

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, emptyId, At: "file:" + fwDataPath),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, outcome.Value!.CellCount);
        Assert.Equal(0, outcome.Value.FormCount);
        Assert.Empty(outcome.Value.Cells);
    }

    [Fact]
    public void UnknownLemmaReturnsNotFoundRefusal()
    {
        var fwDataPath = pristine.CopyProjectFile();
        Seed(fwDataPath);

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, "no-such-lemma", At: "file:" + fwDataPath),
            TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmLemmaNotFound, outcome.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, outcome.Refusal.Reason);
    }

    [Fact]
    public void AmbiguousHeadwordReturnsInvalidArgumentRefusal()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, "bank", At: "file:" + fwDataPath),
            TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmLemmaAmbiguous, outcome.Refusal!.Code);
        Assert.Contains(CanonicalId.FromGuid(seeded.AmbiguousEntryAGuid).Value, outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(CanonicalId.FromGuid(seeded.AmbiguousEntryBGuid).Value, outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpectedTableComparisonReportsMatchedMismatchedUnexpectedAndMissing()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var lemmaId = CanonicalId.FromGuid(seeded.WalkEntryGuid).Value;
        using var temp = TestTempDirectory.Create("motif-paradigm-expected-");
        var expectedPath = temp.Combine("expected.tsv");
        File.WriteAllText(expectedPath, string.Join('\n',
            "lemma\tcell\tform",
            $"{lemmaId}\tbare\twalk",
            $"{lemmaId}\t[Tns:PST]\twalked",
            $"{lemmaId}\t[Tns:FUT]\twillwalk"), Encoding.UTF8);

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, lemmaId, At: "file:" + fwDataPath, ExpectedPath: expectedPath),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var comparison = outcome.Value!.Comparison!;
        Assert.Equal(2, comparison.Matched);
        var mismatch = Assert.Single(comparison.Mismatched);
        Assert.Equal("[Tns:PST]", mismatch.Cell);
        Assert.Equal("wolked", mismatch.ObservedForm);
        Assert.Equal(["walked"], mismatch.ExpectedForms);

        Assert.Contains(comparison.Unexpected, item => item.Cell == "3SG" && item.ObservedForm == "walks");
        Assert.Contains(comparison.Unexpected, item => item.Cell == "[Tns:PROG]" && item.ObservedForm == "walking");

        var missing = Assert.Single(comparison.Missing);
        Assert.Equal("[Tns:FUT]", missing.Cell);
        Assert.Equal(["willwalk"], missing.ExpectedForms);
    }

    [Fact]
    public void ExpectedTableSupportsJsonlFormatAndRejectsInvalidInput()
    {
        using var temp = TestTempDirectory.Create("motif-paradigm-jsonl-");
        var good = temp.Combine("expected.jsonl");
        File.WriteAllText(good, "{\"lemma\":\"walk\",\"cell\":\"bare\",\"form\":\"walk\"}\n", Encoding.UTF8);
        var ok = ParadigmTableQuery.ReadExpectedTable(good);
        Assert.True(ok.Succeeded, ok.Refusal?.Message);
        Assert.Single(ok.Value!);

        var bad = temp.Combine("bad.tsv");
        File.WriteAllText(bad, "only\ttwo\n", Encoding.UTF8);
        var badOutcome = ParadigmTableQuery.ReadExpectedTable(bad);
        Assert.False(badOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmExpectedInvalid, badOutcome.Refusal!.Code);

        var missingOutcome = ParadigmTableQuery.ReadExpectedTable(temp.Combine("absent.tsv"));
        Assert.False(missingOutcome.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmExpectedUnreadable, missingOutcome.Refusal!.Code);
    }

    [Fact]
    public void AssessmentSourceWithFileStateIsRejected()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var lemmaId = CanonicalId.FromGuid(seeded.WalkEntryGuid).Value;

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, lemmaId, At: "file:" + fwDataPath, Analysis: "assessment:a-1"),
            TestActors.Person);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmInvalidRequest, outcome.Refusal!.Code);
    }

    [Fact]
    public void ResponseSerializesCleanlyAsJson()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var lemmaId = CanonicalId.FromGuid(seeded.WalkEntryGuid).Value;

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, lemmaId, At: "file:" + fwDataPath),
            TestActors.Person);

        Assert.True(outcome.Succeeded);
        var json = ProjectionJson.Serialize(outcome.Value!);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(lemmaId, doc.RootElement.GetProperty("lemmaId").GetString());
        Assert.Equal(4, doc.RootElement.GetProperty("cellCount").GetInt32());
        Assert.Equal(5, doc.RootElement.GetProperty("formCount").GetInt32());
    }
}
