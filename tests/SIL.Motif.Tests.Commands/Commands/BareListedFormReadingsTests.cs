using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Covers advisory notices when a Draft adds a bare listed form or variant entry that reads as every value of one feature (#2858).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class BareListedFormReadingsTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly string _root = MachineScope.Scratch("SIL.Motif.BareListedTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AnalyzeFlagsMultipleReadingsDifferingOnlyInOneUnmarkedFeature()
    {
        var casePath = Guid.NewGuid().ToString("D");
        var numPath = Guid.NewGuid().ToString("D");
        var sg = Guid.NewGuid();
        var readings = new[]
        {
            new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = Guid.NewGuid(), [numPath] = sg }),
            new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = Guid.NewGuid(), [numPath] = sg }),
            new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = Guid.NewGuid(), [numPath] = sg }),
            new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = Guid.NewGuid(), [numPath] = sg }),
        };

        var result = BareListedFormReadings.Analyze(new HashSet<string>(StringComparer.Ordinal), readings);
        Assert.NotNull(result);
        Assert.Equal(casePath, result!.Value.FeaturePath);
        Assert.Equal(4, result.Value.ValueIds.Count);
        Assert.Equal(4, result.Value.ReadingCount);
    }

    [Fact]
    public void AnalyzeSkipsWhenEntryNamesFeatureOrSingleReadingOrMultipleFeaturesDiffer()
    {
        var casePath = Guid.NewGuid().ToString("D");
        var numPath = Guid.NewGuid().ToString("D");
        var sg = Guid.NewGuid();
        var pl = Guid.NewGuid();
        var nom = Guid.NewGuid();
        var acc = Guid.NewGuid();

        // Single reading -> null
        Assert.Null(BareListedFormReadings.Analyze(
            new HashSet<string>(StringComparer.Ordinal),
            [new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = nom })]));

        // Entry already specifies case -> null
        Assert.Null(BareListedFormReadings.Analyze(
            new HashSet<string>(StringComparer.Ordinal) { casePath },
            [
                new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = nom }),
                new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = acc }),
            ]));

        // Two features differ (case and number) -> null
        Assert.Null(BareListedFormReadings.Analyze(
            new HashSet<string>(StringComparer.Ordinal),
            [
                new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = nom, [numPath] = sg }),
                new BareListedFormReadings.ReadingFeatures(new Dictionary<string, Guid> { [casePath] = acc, [numPath] = pl }),
            ]));
    }

    [Fact]
    public void CheckEmitsAdvisoryNoticeForUnmarkedVariantWithoutHoldingAndSkipsMarkedOrOvertOrSingle()
    {
        var path = pristine.CopyProjectFile();
        var setup = SeedCaseGrammar(path);

        // 1. Bare listed form with 4 zero-affix readings differing only in Case -> notice, still Green.
        var draft1 = "bare-case";
        var (form1Id, entry1Id) = CreateEntryDraft(path, draft1, "vindarins", setup.VernWs, setup.AnalWs, setup.StemMorphType, setup.PosId, inflTypeId: null);
        var outcome1 = CheckCommand.Run(
            new CheckRequest(path, draft1, ["vindarins"]),
            "pangloss",
            CancellationToken.None,
            MockReadingsInvoker("vindarins", setup.CaseAffixes.Select(a =>
                new ParseAnalysis([
                    new ParseMorph(form1Id.ToString("D"), setup.BaseMsaId.ToString("D"), null, null),
                    new ParseMorph(a.FormId.ToString("D"), a.MsaId.ToString("D"), null, null),
                ])).ToArray()));

        Assert.True(outcome1.Succeeded, outcome1.Refusal?.Code + ": " + outcome1.Refusal?.Message);
        Assert.Equal(TrialGateState.Green, outcome1.Value!.Verdict);
        var notice = Assert.Single(outcome1.Value.UnmarkedVariants!.Rows);
        Assert.Equal("vindarins", notice.Word);
        Assert.Equal("Case", notice.Feature);
        Assert.Equal(4, notice.ReadingCount);
        Assert.Equal(["ACC", "DAT", "GEN", "NOM"], notice.Values);
        Assert.Equal(CanonicalId.FromGuid(entry1Id).Value, notice.EntryId);
        Assert.Contains(outcome1.Value.Page!.Changes, line => line.Contains("vindarins", StringComparison.Ordinal) && line.Contains("4", StringComparison.Ordinal));
        var renderedText = SIL.Motif.Cli.Rendering.CommandTextRenderer.Render(outcome1, asJson: false).Output;
        Assert.Contains("vindarins: 4 readings that differ only in Case", renderedText, StringComparison.Ordinal);
        Assert.Contains("the entry names no Case", renderedText, StringComparison.Ordinal);

        // 2. Entry whose variant type specifies Case=GEN -> no notice.
        var draft2 = "marked-case";
        var (form2Id, _) = CreateEntryDraft(path, draft2, "vindars", setup.VernWs, setup.AnalWs, setup.StemMorphType, setup.PosId, inflTypeId: setup.GenInflTypeId);
        var outcome2 = CheckCommand.Run(
            new CheckRequest(path, draft2, ["vindars"]),
            "pangloss",
            CancellationToken.None,
            MockReadingsInvoker("vindars", setup.CaseAffixes.Select(a =>
                new ParseAnalysis([
                    new ParseMorph(form2Id.ToString("D"), setup.BaseMsaId.ToString("D"), setup.GenInflTypeId.ToString("D"), null),
                    new ParseMorph(a.FormId.ToString("D"), a.MsaId.ToString("D"), null, null),
                ])).ToArray()));
        Assert.True(outcome2.Succeeded, outcome2.Refusal?.Message);
        Assert.Null(outcome2.Value!.UnmarkedVariants);

        // 3. Single bare-form reading -> no notice.
        var draft3 = "single-case";
        var (form3Id, _) = CreateEntryDraft(path, draft3, "vindinum", setup.VernWs, setup.AnalWs, setup.StemMorphType, setup.PosId, inflTypeId: null);
        var outcome3 = CheckCommand.Run(
            new CheckRequest(path, draft3, ["vindinum"]),
            "pangloss",
            CancellationToken.None,
            MockReadingsInvoker("vindinum", [
                new ParseAnalysis([
                    new ParseMorph(form3Id.ToString("D"), setup.BaseMsaId.ToString("D"), null, null),
                    new ParseMorph(setup.CaseAffixes[0].FormId.ToString("D"), setup.CaseAffixes[0].MsaId.ToString("D"), null, null),
                ]),
            ]));
        Assert.True(outcome3.Succeeded, outcome3.Refusal?.Message);
        Assert.Null(outcome3.Value!.UnmarkedVariants);

        // 4. Readings using an overt non-zero affix -> no notice.
        var draft4 = "overt-affix";
        var (form4Id, _) = CreateEntryDraft(path, draft4, "vindar", setup.VernWs, setup.AnalWs, setup.StemMorphType, setup.PosId, inflTypeId: null);
        var outcome4 = CheckCommand.Run(
            new CheckRequest(path, draft4, ["vindar"]),
            "pangloss",
            CancellationToken.None,
            MockReadingsInvoker("vindar", setup.OvertCaseAffixes.Select(a =>
                new ParseAnalysis([
                    new ParseMorph(form4Id.ToString("D"), setup.BaseMsaId.ToString("D"), null, null),
                    new ParseMorph(a.FormId.ToString("D"), a.MsaId.ToString("D"), null, null),
                ])).ToArray()));
        Assert.True(outcome4.Succeeded, outcome4.Refusal?.Message);
        Assert.Null(outcome4.Value!.UnmarkedVariants);
    }

    private sealed record AffixIds(Guid FormId, Guid MsaId);

    private sealed record CaseGrammarSetup(
        string VernWs,
        string AnalWs,
        Guid PosId,
        Guid StemMorphType,
        Guid BaseMsaId,
        Guid GenInflTypeId,
        IReadOnlyList<AffixIds> CaseAffixes,
        IReadOnlyList<AffixIds> OvertCaseAffixes);

    private static CaseGrammarSetup SeedCaseGrammar(string path)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(path);
        var services = cache.ServiceLocator;
        var vernWs = cache.DefaultVernWs;
        var analWs = cache.DefaultAnalWs;
        var vernTag = cache.WritingSystemFactory.GetStrFromWs(vernWs);
        var analTag = cache.WritingSystemFactory.GetStrFromWs(analWs);
        var pos = services.GetInstance<IPartOfSpeechRepository>().AllInstances().First();
        var baseEntry = services.GetInstance<ILexEntryRepository>().AllInstances().First();
        var baseMsa = baseEntry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First();
        var suffixType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);

        Guid genInflTypeId = Guid.Empty;
        var zeroAffixes = new List<AffixIds>();
        var overtAffixes = new List<AffixIds>();

        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(services.ActionHandler, () =>
        {
            var featureSystem = cache.LanguageProject.MsFeatureSystemOA;
            var caseFeat = services.GetInstance<IFsClosedFeatureFactory>().Create();
            featureSystem.FeaturesOC.Add(caseFeat);
            caseFeat.Name.set_String(analWs, "Case");
            caseFeat.Abbreviation.set_String(analWs, "CASE");

            var valFactory = services.GetInstance<IFsSymFeatValFactory>();
            var fsFactory = services.GetInstance<IFsFeatStrucFactory>();
            var closedFactory = services.GetInstance<IFsClosedValueFactory>();
            var entryFactory = services.GetInstance<ILexEntryFactory>();
            var affixFactory = services.GetInstance<IMoAffixAllomorphFactory>();
            var msaFactory = services.GetInstance<IMoInflAffMsaFactory>();

            IFsSymFeatVal? genVal = null;
            foreach (var label in new[] { "NOM", "ACC", "DAT", "GEN" })
            {
                var val = valFactory.Create();
                caseFeat.ValuesOC.Add(val);
                val.Name.set_String(analWs, label);
                val.Abbreviation.set_String(analWs, label);
                if (label == "GEN") genVal = val;

                AffixIds MakeAffix(string text)
                {
                    var entry = entryFactory.Create();
                    var form = affixFactory.Create();
                    entry.LexemeFormOA = form;
                    form.MorphTypeRA = suffixType;
                    form.Form.set_String(vernWs, text);
                    var msa = msaFactory.Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = pos;
                    var fs = fsFactory.Create();
                    msa.InflFeatsOA = fs;
                    var spec = closedFactory.Create();
                    fs.FeatureSpecsOC.Add(spec);
                    spec.FeatureRA = caseFeat;
                    spec.ValueRA = val;
                    return new AffixIds(form.Guid, msa.Guid);
                }

                zeroAffixes.Add(MakeAffix(""));
                overtAffixes.Add(MakeAffix("s"));
            }

            var inflType = services.GetInstance<ILexEntryInflTypeFactory>().Create();
            cache.LanguageProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
            inflType.Name.set_String(analWs, "Genitive");
            var inflFs = fsFactory.Create();
            inflType.InflFeatsOA = inflFs;
            var inflSpec = closedFactory.Create();
            inflFs.FeatureSpecsOC.Add(inflSpec);
            inflSpec.FeatureRA = caseFeat;
            inflSpec.ValueRA = genVal!;
            genInflTypeId = inflType.Guid;
        });

        new FwDataProjectLoader().Save(cache);
        return new CaseGrammarSetup(
            vernTag, analTag, pos.Guid, MoMorphTypeTags.kguidMorphStem, baseMsa.Guid, genInflTypeId, zeroAffixes, overtAffixes);
    }

    private static (Guid FormId, Guid EntryId) CreateEntryDraft(
        string path, string draftName, string form, string vernWs, string analWs,
        Guid stemMorphType, Guid posId, Guid? inflTypeId)
    {
        Assert.True(ProposalCommands.New(new(path, Version, draftName, "Add listed form"), TestActors.Person).Succeeded);
        ComposedOperationsResponse composed;
        if (inflTypeId is { } typeGuid)
        {
            Guid baseEntryId;
            using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
                baseEntryId = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().First().Guid;
            var outcome = ProposalCommands.ComposeIntent(new(path, Version, draftName, "compose-author-variant-entry",
                $$$"""{"component":"{{{CanonicalId.FromGuid(baseEntryId).Value}}}","variantType":"{{{CanonicalId.FromGuid(typeGuid).Value}}}","form":"{{{form}}}","formWs":"{{{vernWs}}}","morphType":"{{{CanonicalId.FromGuid(stemMorphType).Value}}}"}"""),
                TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            composed = outcome.Value!;
        }
        else
        {
            var outcome = ProposalCommands.ComposeIntent(new(path, Version, draftName, "compose-author-lexical-entry",
                $$$"""{"form":"{{{form}}}","formWs":"{{{vernWs}}}","morphType":"{{{CanonicalId.FromGuid(stemMorphType).Value}}}","gloss":"wind","analysisWs":"{{{analWs}}}","msa":{"kind":"stem","category":"{{{CanonicalId.FromGuid(posId).Value}}}"}}"""),
                TestActors.Person);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            composed = outcome.Value!;
        }

        var entryId = Guid.Empty;
        var formId = Guid.Empty;
        foreach (var op in composed.Operations)
        {
            if (op.Kind == "lexical/lexDb/createEntries" && op.EntityId is { } eid)
                entryId = CanonicalId.Parse(eid).ToGuid();
            else if (op.Kind == "lexical/lexEntry/createLexemeForm" && op.EntityId is { } fid)
                formId = CanonicalId.Parse(fid).ToGuid();
        }
        Assert.NotEqual(Guid.Empty, entryId);
        Assert.NotEqual(Guid.Empty, formId);
        return (formId, entryId);
    }

    private static FakeInvoker MockReadingsInvoker(string targetWord, IReadOnlyList<ParseAnalysis> afterAnalyses)
    {
        var call = 0;
        var targetNfd = targetWord.Normalize(NormalizationForm.FormD);
        return new FakeInvoker
        {
            Respond = request =>
            {
                var batch = (PanGlossRequest.Batch)request;
                var dirWork = batch.WorkDirectory!;
                Directory.CreateDirectory(dirWork);
                var afterPass = ++call > 1;
                var tsv = new StringBuilder("idx\tword\telapsed_ms\tstatus\tsignature\twork_steps\n");
                var jsonl = new StringBuilder();
                for (var i = 0; i < batch.Words.Count; i++)
                {
                    var w = batch.Words[i];
                    var analyses = afterPass && w == targetNfd ? afterAnalyses : [];
                    tsv.Append(i).Append('\t').Append(w).Append("\t1\tok\t")
                        .Append(analyses.Count > 0 ? "r1" : "-").Append("\t10\n");
                    var row = new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, false,
                        analyses, []) { SchemaVersion = ParseMorphEvidence.SchemaVersion };
                    jsonl.Append(JsonSerializer.Serialize(row, ParseMorphEvidence.JsonOptions)).Append('\n');
                }
                File.WriteAllText(Path.Combine(dirWork, "out.tsv"), tsv.ToString());
                File.WriteAllText(Path.Combine(dirWork, "analyses.jsonl"), jsonl.ToString());
                return new PanGlossOutcome.Completed("", "", TimeSpan.Zero);
            },
        };
    }
}
