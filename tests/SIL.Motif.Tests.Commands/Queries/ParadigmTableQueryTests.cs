using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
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

    [Fact]
    public void FeatureValueAndInflTypeFallBackToNameWhenAbbreviationIsEmpty()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid entryGuid = Guid.Empty;
        using (var lease = ProjectApplyLease.TryAcquire(fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(fwDataPath, lease))
        {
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

                var feat = services.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feat);
                feat.Name.set_String(analWs, TsStringUtils.MakeString("Tense", analWs));

                var pastVal = services.GetInstance<IFsSymFeatValFactory>().Create();
                feat.ValuesOC.Add(pastVal);
                pastVal.Name.set_String(analWs, TsStringUtils.MakeString("Past", analWs));

                var inflType = services.GetInstance<ILexEntryInflTypeFactory>().Create();
                cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
                inflType.Name.set_String(analWs, TsStringUtils.MakeString("Suppletive", analWs));

                var entry = services.GetInstance<ILexEntryFactory>().Create();
                entryGuid = entry.Guid;
                var stem = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = stem;
                stem.MorphTypeRA = stemType;
                stem.Form.set_String(vernWs, TsStringUtils.MakeString("go", vernWs));
                var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = verbPos;

                var affix = services.GetInstance<ILexEntryFactory>().Create();
                var affixForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                affix.LexemeFormOA = affixForm;
                affixForm.MorphTypeRA = suffixType;
                affixForm.Form.set_String(vernWs, TsStringUtils.MakeString("ed", vernWs));
                var affixMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                affix.MorphoSyntaxAnalysesOC.Add(affixMsa);
                affixMsa.PartOfSpeechRA = verbPos;
                var fs = services.GetInstance<IFsFeatStrucFactory>().Create();
                affixMsa.InflFeatsOA = fs;
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                fs.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = feat;
                spec.ValueRA = pastVal;

                var wfPast = services.GetInstance<IWfiWordformFactory>().Create();
                wfPast.Form.set_String(vernWs, TsStringUtils.MakeString("goed", vernWs));
                var aPast = services.GetInstance<IWfiAnalysisFactory>().Create();
                wfPast.AnalysesOC.Add(aPast);
                var b1 = services.GetInstance<IWfiMorphBundleFactory>().Create();
                aPast.MorphBundlesOS.Add(b1);
                b1.MorphRA = stem;
                b1.MsaRA = msa;
                var b2 = services.GetInstance<IWfiMorphBundleFactory>().Create();
                aPast.MorphBundlesOS.Add(b2);
                b2.MorphRA = affixForm;
                b2.MsaRA = affixMsa;

                var wfSup = services.GetInstance<IWfiWordformFactory>().Create();
                wfSup.Form.set_String(vernWs, TsStringUtils.MakeString("went", vernWs));
                var aSup = services.GetInstance<IWfiAnalysisFactory>().Create();
                wfSup.AnalysesOC.Add(aSup);
                var b3 = services.GetInstance<IWfiMorphBundleFactory>().Create();
                aSup.MorphBundlesOS.Add(b3);
                b3.MorphRA = stem;
                b3.MsaRA = msa;
                b3.InflTypeRA = inflType;
            });
            loader.Save(cache);
        }

        var outcome = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, CanonicalId.FromGuid(entryGuid).Value, At: "file:" + fwDataPath),
            TestActors.Person);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var cells = outcome.Value!.Cells;
        Assert.Contains(cells, cell => cell.Cell == "[Tense:Past]" && cell.Forms.SequenceEqual(["goed"]));
        Assert.Contains(cells, cell => cell.Cell == "Suppletive" && cell.Forms.SequenceEqual(["went"]));
    }

    [Fact]
    public void ExpectedTableMatchesLexemeFormForHomographNumberedEntryAndRefusesZeroMatches()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid entryAGuid = Guid.Empty;
        using (var lease = ProjectApplyLease.TryAcquire(fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(fwDataPath, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var vernWs = cache.DefaultVernWs;
                var stemType = cache.LangProject.LexDbOA.MorphTypesOA.PossibilitiesOS.OfType<IMoMorphType>()
                    .First(item => item.Guid == MoMorphTypeTags.kguidMorphStem);

                ILexEntry MakeHomograph(int homograph)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create();
                    entry.HomographNumber = homograph;
                    var stem = services.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = stem;
                    stem.MorphTypeRA = stemType;
                    stem.Form.set_String(vernWs, TsStringUtils.MakeString("bank", vernWs));
                    var msa = services.GetInstance<IMoStemMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    return entry;
                }

                var entryA = MakeHomograph(1);
                entryAGuid = entryA.Guid;
                _ = MakeHomograph(2);

                var wf = services.GetInstance<IWfiWordformFactory>().Create();
                wf.Form.set_String(vernWs, TsStringUtils.MakeString("bank", vernWs));
                var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                wf.AnalysesOC.Add(analysis);
                var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = entryA.LexemeFormOA;
                bundle.MsaRA = entryA.MorphoSyntaxAnalysesOC.First();
            });
            loader.Save(cache);
        }

        using var temp = TestTempDirectory.Create("motif-paradigm-homograph-");
        var matchingExpected = temp.Combine("matching.tsv");
        File.WriteAllText(matchingExpected, "lemma\tcell\tform\nbank\tbare\tbank\n", Encoding.UTF8);

        var ok = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, CanonicalId.FromGuid(entryAGuid).Value, At: "file:" + fwDataPath, ExpectedPath: matchingExpected),
            TestActors.Person);
        Assert.True(ok.Succeeded, ok.Refusal?.Message);
        Assert.Equal(1, ok.Value!.Comparison!.Matched);
        Assert.Empty(ok.Value.Comparison.Unexpected);

        var noMatchExpected = temp.Combine("nomatch.tsv");
        File.WriteAllText(noMatchExpected, "lemma\tcell\tform\nwronglemma\tbare\tbank\n", Encoding.UTF8);
        var refused = ParadigmTableQuery.Table(
            new ParadigmTableRequest(null, CanonicalId.FromGuid(entryAGuid).Value, At: "file:" + fwDataPath, ExpectedPath: noMatchExpected),
            TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmExpectedInvalid, refused.Refusal!.Code);
    }

    [Fact]
    public void TableReadsSavedAssessmentEndToEndAndRejectsStateMismatches()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var seeded = Seed(fwDataPath);
        var lemmaId = CanonicalId.FromGuid(seeded.WalkEntryGuid).Value;
        using var root = TestTempDirectory.Create("motif-paradigm-assess-");

        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath, NoBackground: true), root.FullName);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var currentToken = captured.Value!.Token;

        void RecordAssessment(string id, CanonicalId? proposalId, BaselineToken token, AssessedWord[] words)
        {
            using var database = ProjectMotifDatabase.Open(fwDataPath);
            if (proposalId is { } pid)
            {
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT OR IGNORE INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
                command.Parameters.AddWithValue("$id", pid.Value);
                command.ExecuteNonQuery();
            }
            var work = ParserWorkLimit.Default;
            var selected = words.Select(word => word.Word).ToArray();
            var scope = ScopeCodec.Write(new StoredScope.Trial("words", selected, [AssessmentKind.Coverage], null, work));
            var evidence = new BatchInvocationEvidence(id, null, "sha256:src", "sha256:parser", null, "sha256:words", null,
                "sha256:tsv", null, "sha256:err", null, work, 1)
            {
                GrammarDigest = "sha256:gram",
                GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
            };
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                id, proposalId, proposalId is null ? null : "sha256:intent", "pangloss",
                AssessmentKinds.Coverage, scope, "sha256:scope",
                new AssessmentSubject.Words(Selection.Create("run", selected), "whitespace", "1"),
                JsonSerializer.Serialize(token, MotifJson.CreateOptions()), "sha256:out", "sha256:sem",
                "sha256:gram", "fp", "pipe", 0, new AssessmentRecordMaterial.Words(words, evidence), "2026-09-25T10:00:00Z"));
        }

        var missingGuid = Guid.NewGuid().ToString("D");
        var words = new[]
        {
            new AssessedWord("walked", WordOutcome.Analysed.ToStoredOutcome(), [])
            {
                Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "walked", 1, false, false, false,
                [
                    new ParseAnalysis(
                    [
                        new ParseMorph(seeded.WalkStemAllomorphGuid.ToString("D"), seeded.WalkStemMsaGuid.ToString("D"), null, null),
                        new ParseMorph(seeded.PastAffixFormGuid.ToString("D"), seeded.PastAffixMsaGuid.ToString("D"), null, null),
                    ]),
                    new ParseAnalysis(
                    [
                        new ParseMorph(missingGuid, seeded.WalkStemMsaGuid.ToString("D"), null, null),
                    ]),
                ], []),
            },
        };

        var baselineId = "a-base-" + Guid.NewGuid().ToString("N")[..6];
        RecordAssessment(baselineId, proposalId: null, currentToken, words);

        var ok = ParadigmTableQuery.Table(
            new ParadigmTableRequest(fwDataPath, lemmaId, Analysis: "assessment:" + baselineId),
            TestActors.Person);
        Assert.True(ok.Succeeded, ok.Refusal?.Message);
        Assert.Equal("assessment:" + baselineId, ok.Value!.Source);
        Assert.Equal("baseline", ok.Value.At);
        Assert.Contains(ok.Value.Cells, cell => cell.Cell == "[Tns:PST]" && cell.Forms.SequenceEqual(["walked"]));
        Assert.Equal(1, ok.Value.UnresolvedMorphCount);

        var proposalGuid = CanonicalId.FromGuid(Guid.NewGuid());
        var proposalAssessId = "a-prop-" + Guid.NewGuid().ToString("N")[..6];
        RecordAssessment(proposalAssessId, proposalId: proposalGuid, currentToken, words);
        var propMismatch = ParadigmTableQuery.Table(
            new ParadigmTableRequest(fwDataPath, lemmaId, Analysis: "assessment:" + proposalAssessId),
            TestActors.Person);
        Assert.False(propMismatch.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmInvalidRequest, propMismatch.Refusal!.Code);
        Assert.Contains(proposalGuid.Value, propMismatch.Refusal.Message, StringComparison.Ordinal);

        var staleToken = new BaselineToken(
            currentToken.ProjectIdentity,
            "sha256:" + new string('0', 64),
            currentToken.ProjectionVersion,
            currentToken.CapturedUtc,
            currentToken.BundleDigest);
        var staleAssessId = "a-stale-" + Guid.NewGuid().ToString("N")[..6];
        RecordAssessment(staleAssessId, proposalId: null, staleToken, words);
        var staleMismatch = ParadigmTableQuery.Table(
            new ParadigmTableRequest(fwDataPath, lemmaId, Analysis: "assessment:" + staleAssessId),
            TestActors.Person);
        Assert.False(staleMismatch.Succeeded);
        Assert.Equal(RefusalCodes.ParadigmInvalidRequest, staleMismatch.Refusal!.Code);
    }
}
