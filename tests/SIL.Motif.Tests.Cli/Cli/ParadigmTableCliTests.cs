using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Cli;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>End-to-end CLI tests for <c>motif paradigm table</c>.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
[Trait("MotifTestLevel", "Integration")]
public sealed class ParadigmTableCliTests(PristineProjectFixture pristine)
{
    private static string SeedVerbWithPast(string file)
    {
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(file)!;
        using var cache = loader.LoadCacheForWrite(file, lease);
        string lemmaId = "";
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analWs = cache.DefaultAnalWs;
            var vernWs = cache.DefaultVernWs;
            var stemType = cache.LangProject.LexDbOA.MorphTypesOA.PossibilitiesOS.OfType<IMoMorphType>()
                .First(item => item.Guid == MoMorphTypeTags.kguidMorphStem);
            var suffixType = cache.LangProject.LexDbOA.MorphTypesOA.PossibilitiesOS.OfType<IMoMorphType>()
                .First(item => item.Guid == MoMorphTypeTags.kguidMorphSuffix);

            var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(analWs, TsStringUtils.MakeString("Verb", analWs));

            var feat = services.GetInstance<IFsClosedFeatureFactory>().Create();
            cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feat);
            feat.Abbreviation.set_String(analWs, TsStringUtils.MakeString("Tns", analWs));
            var pst = services.GetInstance<IFsSymFeatValFactory>().Create();
            feat.ValuesOC.Add(pst);
            pst.Abbreviation.set_String(analWs, TsStringUtils.MakeString("PST", analWs));

            var entry = services.GetInstance<ILexEntryFactory>().Create();
            var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.MorphTypeRA = stemType;
            lexeme.Form.set_String(vernWs, TsStringUtils.MakeString("run", vernWs));
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = pos;
            var sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.MorphoSyntaxAnalysisRA = msa;
            sense.Gloss.set_String(analWs, TsStringUtils.MakeString("run", analWs));

            var affix = services.GetInstance<ILexEntryFactory>().Create();
            var affixForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            affix.LexemeFormOA = affixForm;
            affixForm.MorphTypeRA = suffixType;
            affixForm.Form.set_String(vernWs, TsStringUtils.MakeString("d", vernWs));
            var inflMsa = services.GetInstance<IMoInflAffMsaFactory>().Create();
            affix.MorphoSyntaxAnalysesOC.Add(inflMsa);
            inflMsa.PartOfSpeechRA = pos;
            var fs = services.GetInstance<IFsFeatStrucFactory>().Create();
            inflMsa.InflFeatsOA = fs;
            var spec = services.GetInstance<IFsClosedValueFactory>().Create();
            fs.FeatureSpecsOC.Add(spec);
            spec.FeatureRA = feat;
            spec.ValueRA = pst;

            var wf = services.GetInstance<IWfiWordformFactory>().Create();
            wf.Form.set_String(vernWs, TsStringUtils.MakeString("rund", vernWs));
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wf.AnalysesOC.Add(analysis);
            var b1 = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(b1);
            b1.MorphRA = lexeme;
            b1.MsaRA = msa;
            var b2 = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(b2);
            b2.MorphRA = affixForm;
            b2.MsaRA = inflMsa;

            lemmaId = CanonicalId.FromGuid(entry.Guid).Value;
        });
        loader.Save(cache);
        return lemmaId;
    }

    [Fact]
    public async Task TextAndJsonOutputsRenderCellsAndRefuseUnknownLemma()
    {
        var fwDataPath = pristine.CopyProjectFile();
        using var worker = TestTempDirectory.Create("motif-paradigm-cli-");
        var lemmaId = SeedVerbWithPast(fwDataPath);

        var textResult = await CliInProcess.RunAsync(worker.FullName, null, false,
            ["paradigm", "table", "--lemma", lemmaId, "--at", "file:" + fwDataPath]);
        Assert.Equal(0, textResult.ExitCode);
        Assert.Contains("[Tns:PST]", textResult.Output, StringComparison.Ordinal);
        Assert.Contains("rund", textResult.Output, StringComparison.Ordinal);

        var jsonResult = await CliInProcess.RunAsync(worker.FullName, null, false,
            ["paradigm", "table", "--lemma", lemmaId, "--at", "file:" + fwDataPath, "--json"]);
        Assert.Equal(0, jsonResult.ExitCode);
        Assert.Equal("", jsonResult.Error);
        using (var doc = JsonDocument.Parse(jsonResult.Output))
        {
            Assert.Equal(lemmaId, doc.RootElement.GetProperty("lemmaId").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("cellCount").GetInt32());
        }

        var outPath = worker.Combine("table.json");
        var outResult = await CliInProcess.RunAsync(worker.FullName, null, false,
            ["paradigm", "table", "--lemma", lemmaId, "--at", "file:" + fwDataPath, "--out", outPath]);
        Assert.Equal(0, outResult.ExitCode);
        Assert.True(File.Exists(outPath));
        Assert.Contains("Wrote 1 cell(s)", outResult.Output, StringComparison.Ordinal);

        var missingResult = await CliInProcess.RunAsync(worker.FullName, null, false,
            ["paradigm", "table", "--lemma", "missing-entry", "--at", "file:" + fwDataPath, "--json"]);
        Assert.NotEqual(0, missingResult.ExitCode);
        Assert.Equal("", missingResult.Output);
        using var errDoc = JsonDocument.Parse(missingResult.Error);
        Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(RefusalCodes.ParadigmLemmaNotFound, errDoc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ExpectedFileAndUsageErrorsBehaveThroughCli()
    {
        var fwDataPath = pristine.CopyProjectFile();
        using var worker = TestTempDirectory.Create("motif-paradigm-cli-err-");
        var lemmaId = SeedVerbWithPast(fwDataPath);
        var expected = worker.Combine("expected.tsv");
        File.WriteAllText(expected, $"lemma\tcell\tform\n{lemmaId}\t[Tns:PST]\trund\n{lemmaId}\tbare\trun\n", Encoding.UTF8);

        var compared = await CliInProcess.RunAsync(worker.FullName, null, false,
            ["paradigm", "table", "--lemma", lemmaId, "--at", "file:" + fwDataPath, "--expected", expected, "--json"]);
        Assert.Equal(0, compared.ExitCode);
        using (var doc = JsonDocument.Parse(compared.Output))
        {
            var cmp = doc.RootElement.GetProperty("comparison");
            Assert.Equal(1, cmp.GetProperty("matched").GetInt32());
            Assert.Equal("bare", cmp.GetProperty("missing")[0].GetProperty("cell").GetString());
        }

        var badSubverb = await CliInProcess.RunAsync(worker.FullName, null, false, ["paradigm"]);
        Assert.NotEqual(0, badSubverb.ExitCode);
        Assert.Contains("paradigm table", badSubverb.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RefusalCodes.ParadigmLemmaNotFound, FailureReason.NotFound)]
    [InlineData(RefusalCodes.ParadigmLemmaAmbiguous, FailureReason.InvalidArgument)]
    public void LemmaRefusalNextStepsRenderValidQueryEntriesCommand(string code, FailureReason reason)
    {
        var next = CliNext.For(reason, code);
        Assert.Contains("motif query entries --project", next, StringComparison.Ordinal);
        Assert.DoesNotContain("query subject", next, StringComparison.Ordinal);
        Assert.DoesNotContain("--subject", next, StringComparison.Ordinal);
        Assert.DoesNotContain("--from", next, StringComparison.Ordinal);
    }
}
