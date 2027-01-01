using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The streaming reader of the project file gives the catalog and the form lookup LibLCM gives; LibLCM is the oracle here only.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class FwdataLexiconParityTests(PristineProjectFixture pristine)
{
    // Set to a folder of read-only copies of lane projects to check them too.
    private const string RealProjects = "MOTIF_FWDATA_PARITY_DIR";

    private string Synthetic()
    {
        using var cache = pristine.NewScratch();
        var services = cache.ServiceLocator;
        var vern = cache.DefaultVernWs;
        var anal = cache.DefaultAnalWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var types = services.GetInstance<IMoMorphTypeRepository>();
            ILexEntry Entry(string form, Guid type, bool affix, string? citation = null)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                IMoForm lexeme = affix ? services.GetInstance<IMoAffixAllomorphFactory>().Create() : services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = lexeme;
                lexeme.MorphTypeRA = types.GetObject(type);
                lexeme.Form.set_String(vern, form);
                if (citation is not null) entry.CitationForm.set_String(vern, citation);
                return entry;
            }
            ILexSense Sense(ILexEntry entry, IMoMorphSynAnalysis? msa, string? gloss, int ws)
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                if (msa is not null) sense.MorphoSyntaxAnalysisRA = msa;
                if (gloss is not null) sense.Gloss.set_String(ws, TsStringUtils.MakeString(gloss, ws));
                return sense;
            }
            services.WritingSystemManager.GetOrSet("fr", out var french);
            cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Add(french);
            cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Add(french);
            services.WritingSystemManager.GetOrSet("de", out var german);
            cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Add(german);
            var other = Entry("lu", MoMorphTypeTags.kguidMorphStem, false);
            var otherMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            other.MorphoSyntaxAnalysesOC.Add(otherMsa);
            Sense(other, otherMsa, "mond", german.Handle);
            var stem = Entry("kaon", MoMorphTypeTags.kguidMorphStem, false);
            var stemMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            stem.MorphoSyntaxAnalysesOC.Add(stemMsa);
            Sense(stem, stemMsa, "eat é", anal);
            var homograph = Entry("kaon", MoMorphTypeTags.kguidMorphStem, false);
            var homographMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            homograph.MorphoSyntaxAnalysesOC.Add(homographMsa);
            Sense(homograph, homographMsa, "fire", anal);
            var cited = Entry("laba", MoMorphTypeTags.kguidMorphStem, false, "Laba");
            var citedMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            cited.MorphoSyntaxAnalysesOC.Add(citedMsa);
            Sense(cited, citedMsa, "wash", vern);
            var suffix = Entry("-an", MoMorphTypeTags.kguidMorphSuffix, true);
            var alternate = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            suffix.AlternateFormsOS.Add(alternate);
            alternate.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            alternate.Form.set_String(vern, "-han");
            var inflected = services.GetInstance<IMoInflAffMsaFactory>().Create();
            var derived = services.GetInstance<IMoDerivAffMsaFactory>().Create();
            suffix.MorphoSyntaxAnalysesOC.Add(inflected);
            suffix.MorphoSyntaxAnalysesOC.Add(derived);
            Sense(suffix, derived, "nominal", anal);
            Sense(suffix, inflected, "plural", anal);
            var prefix = Entry("pa-", MoMorphTypeTags.kguidMorphPrefix, true);
            var prefixMsa = services.GetInstance<IMoUnclassifiedAffixMsaFactory>().Create();
            prefix.MorphoSyntaxAnalysesOC.Add(prefixMsa);
            var noSense = Entry("mu", MoMorphTypeTags.kguidMorphStem, false);
            noSense.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            // Entries with a form only in a second vernacular, only an alternate form, and no form.
            var second = Entry("zz", MoMorphTypeTags.kguidMorphStem, false);
            ((IMoForm)second.LexemeFormOA).Form.set_String(vern, TsStringUtils.EmptyString(vern));
            ((IMoForm)second.LexemeFormOA).Form.set_String(services.WritingSystemManager.GetWsFromStr("es"), "segundo");
            second.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            var onlyAlternate = Entry("yy", MoMorphTypeTags.kguidMorphSuffix, true);
            ((IMoForm)onlyAlternate.LexemeFormOA).Form.set_String(vern, TsStringUtils.EmptyString(vern));
            var alone = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            onlyAlternate.AlternateFormsOS.Add(alone);
            alone.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            alone.Form.set_String(vern, "-solo");
            onlyAlternate.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoInflAffMsaFactory>().Create());
            // Alternate 1 is empty in the default vernacular, alternate 2 is "-ko": LibLCM looks at the first only.
            var secondAlternate = Entry("ww", MoMorphTypeTags.kguidMorphSuffix, true);
            ((IMoForm)secondAlternate.LexemeFormOA).Form.set_String(vern, TsStringUtils.EmptyString(vern));
            var blank = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            secondAlternate.AlternateFormsOS.Add(blank);
            blank.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            blank.Form.set_String(vern, TsStringUtils.EmptyString(vern));
            var later = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            secondAlternate.AlternateFormsOS.Add(later);
            later.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            later.Form.set_String(vern, "-ko");
            secondAlternate.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoInflAffMsaFactory>().Create());
            var empty = Entry("xx", MoMorphTypeTags.kguidMorphPrefix, true);
            ((IMoForm)empty.LexemeFormOA).Form.set_String(vern, TsStringUtils.EmptyString(vern));
            empty.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoUnclassifiedAffixMsaFactory>().Create());
            // Affix shapes: cited suffix, alternate-only entry, affix process, deriv step, unglossed sense over a subsense.
            var citedSuffix = Entry("-ak", MoMorphTypeTags.kguidMorphSuffix, true, "ak");
            citedSuffix.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoInflAffMsaFactory>().Create());
            var noLexeme = services.GetInstance<ILexEntryFactory>().Create();
            var onlyForm = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            noLexeme.AlternateFormsOS.Add(onlyForm);
            onlyForm.MorphTypeRA = types.GetObject(MoMorphTypeTags.kguidMorphSuffix);
            onlyForm.Form.set_String(vern, "-nolex");
            noLexeme.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoInflAffMsaFactory>().Create());
            var process = Entry("pr", MoMorphTypeTags.kguidMorphSuffix, true);
            var processForm = services.GetInstance<IMoAffixProcessFactory>().Create();
            process.AlternateFormsOS.Add(processForm);
            processForm.Form.set_String(vern, "-proc");
            process.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoDerivStepMsaFactory>().Create());
            var nested = Entry("nest", MoMorphTypeTags.kguidMorphStem, false);
            var nestedMsa = services.GetInstance<IMoStemMsaFactory>().Create();
            nested.MorphoSyntaxAnalysesOC.Add(nestedMsa);
            var top = Sense(nested, nestedMsa, null, anal);
            var sub = services.GetInstance<ILexSenseFactory>().Create();
            top.SensesOS.Add(sub);
            sub.MorphoSyntaxAnalysisRA = nestedMsa;
            sub.Gloss.set_String(anal, TsStringUtils.MakeString("inner", anal));
            // A category with a subcategory, a stem under each, and a category with no abbreviation.
            IPartOfSpeech Category(string name, string? abbreviation)
            {
                var category = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                category.Name.set_String(anal, name);
                if (abbreviation is not null) category.Abbreviation.set_String(anal, abbreviation);
                return category;
            }
            var verb = Category("Verb", "v");
            var transitive = services.GetInstance<IPartOfSpeechFactory>().Create();
            verb.SubPossibilitiesOS.Add(transitive);
            transitive.Name.set_String(anal, "Transitive \u00e9");
            transitive.Abbreviation.set_String(anal, "vt");
            stemMsa.PartOfSpeechRA = transitive;
            citedMsa.PartOfSpeechRA = verb;
            nestedMsa.PartOfSpeechRA = Category("Noun", null);
            var unused = Entry("ba", MoMorphTypeTags.kguidMorphStem, false);
            unused.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            unused.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
            Sense(unused, null, "first sense", anal);
            // English is no analysis language now, so the glosses written in it are found only by the last step.
            cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Remove(cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.First(item => item.Id == "en"));
            cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Remove(cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.First(item => item.Id == "en"));
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return cache.ProjectId.Path;
    }

    [Fact]
    public void AnIrregularVariantTypeLoadsItsNameGlossAppendAndFeaturesIntoParseJson()
    {
        Guid inflTypeId = Guid.Empty, formId = Guid.Empty, msaId = Guid.Empty;
        string path;
        using (var cache = pristine.NewScratch())
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var entry = services.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                formId = entry.LexemeFormOA.Guid;
                msaId = entry.MorphoSyntaxAnalysesOC.First().Guid;

                var featSystem = cache.LangProject.MsFeatureSystemOA
                    ?? (cache.LangProject.MsFeatureSystemOA = services.GetInstance<IFsFeatureSystemFactory>().Create());
                var caseFeat = services.GetInstance<IFsClosedFeatureFactory>().Create();
                featSystem.FeaturesOC.Add(caseFeat);
                caseFeat.Name.set_String(cache.DefaultAnalWs, "case");
                var dativeVal = services.GetInstance<IFsSymFeatValFactory>().Create();
                caseFeat.ValuesOC.Add(dativeVal);
                dativeVal.Name.set_String(cache.DefaultAnalWs, "dative");

                var inflType = services.GetInstance<ILexEntryInflTypeFactory>().Create();
                cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(inflType);
                inflType.Name.set_String(cache.DefaultAnalWs, "DAT variant");
                inflType.GlossAppend.set_String(cache.DefaultAnalWs, ".DAT");
                var feats = services.GetInstance<IFsFeatStrucFactory>().Create();
                inflType.InflFeatsOA = feats;
                var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                feats.FeatureSpecsOC.Add(spec);
                spec.FeatureRA = caseFeat;
                spec.ValueRA = dativeVal;
                inflTypeId = inflType.Guid;
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }

        var catalog = MorphCatalog.Load(path, null, out var failure)!;
        Assert.Null(failure);
        var inflTypeGuid = inflTypeId.ToString("D");
        var formGuid = formId.ToString("D");
        var msaGuid = msaId.ToString("D");
        var info = catalog.InflType(inflTypeGuid);
        Assert.NotNull(info);
        Assert.Equal("DAT variant", info!.Value.Name);
        Assert.Equal(".DAT", info.Value.GlossAppend);
        Assert.Equal("[case:dative]", info.Value.Features);

        var row = $$$"""{"schema":"pangloss.parse-analysis","schemaVersion":1,"word":"mer","capped":false,"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{"form":"{{{formGuid}}}","msa":"{{{msaGuid}}}","inflType":"{{{inflTypeGuid}}}"}],"spans":{"surface":"mer","morphemes":[{"item":0,"spans":[{"offsets":[0,3],"text":"mer"}]}]}}]}""";
        var dir = Path.GetDirectoryName(path)!;
        var batchPath = Path.Combine(dir, "analyses.jsonl");
        File.WriteAllText(batchPath, row + "\n");
        File.WriteAllText(Path.Combine(dir, "out.tsv"), "0\tmer\t1\tok\t-\n");
        var index = RealizesParseIndex.FromBatch(batchPath, ["mer"]);
        var readings = new ParsedReadings(index, catalog).Get("mer")!;
        var morph = SIL.Motif.Contract.Query.Corpus.ParseJson.Of(
            SIL.Motif.Contract.Query.Corpus.RowParse.Of("mer", readings), ["en"])["readings"]![0]!["morphs"]![0]!.AsObject();

        Assert.Equal(inflTypeGuid, (string)morph["inflType"]!);
        Assert.Equal("DAT variant", (string)morph["inflTypeName"]!);
        Assert.Equal(".DAT", (string)morph["glossAppend"]!);
        Assert.Equal("[case:dative]", (string)morph["inflTypeFeatures"]!);
    }

    [Fact]
    public void ASyntheticProjectReadsAsLibLcmReadsIt() => AssertParity(Synthetic());

    [Fact]
    public void AStemTakesItsCategoryAndEveryCategoryAboveItAndABareStemTakesNone()
    {
        var lexicon = FwdataLexicon.Read(Synthetic(), withForms: false);
        var stems = lexicon.Analyses.Where(row => row.Kind == MorphKinds.Stem && row.RootClasses is not null).Select(row => string.Join("|", row.RootClasses!)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Noun", "Transitive e\u0301|vt|Verb|v", "Verb|v"], stems.Where(stem => !stem.StartsWith("Seeded", StringComparison.Ordinal)).Distinct());
        Assert.Contains(lexicon.Analyses, row => row.Kind == MorphKinds.Stem && row.RootClasses is null);
        Assert.Contains(lexicon.Categories, category => category.Name == "Noun" && category.Abbreviation is null);
    }

    [Fact]
    public void EveryAllomorphOfTheFileIsReadWithoutTheForms()
    {
        var path = Synthetic();
        var expected = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), "<rt class=\"Mo(?:\\w*Allomorph|AffixProcess)\" guid=\"([0-9a-fA-F-]+)\"")
            .Select(match => match.Groups[1].Value).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.NotEmpty(expected);
        var read = FwdataLexicon.Read(path, withForms: false).Allomorphs.Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(expected, read);
    }

    [Fact]
    public void TheHomographsAreNumberedAsLibLcmNumbersThem()
    {
        var lexicon = FwdataLexicon.Read(Synthetic(), withForms: true);
        var kaon = lexicon.Forms!.Entries.Where(entry => entry.HeadWord.StartsWith("kaon", StringComparison.Ordinal)).Select(entry => entry.HeadWord).Order().ToList();
        Assert.Equal(["kaon1", "kaon2"], kaon);
    }

    [Fact]
    public void ABatchOfBlocksReadsTheFileOnceUntilOneNeedsTheForms()
    {
        var path = Synthetic();
        var read = new CatalogRead();
        Assert.NotNull(read.Load(path, null, out _, withForms: false));
        Assert.NotNull(read.Load(path, null, out _, withForms: false));
        Assert.Equal(1, read.Loads);
        Assert.NotNull(read.Load(path, null, out _, withForms: true)?.Forms);
        Assert.Equal(2, read.Loads);
        Assert.NotNull(read.Load(path, null, out _, withForms: true));
        Assert.NotNull(read.Load(path, null, out _, withForms: false));
        Assert.Equal(2, read.Loads);
        var other = CopyOf(path);
        try
        {
            Assert.NotNull(read.Load(other, null, out _, withForms: false));
            Assert.Equal(3, read.Loads);
        }
        finally { Directory.Delete(Path.GetDirectoryName(other)!, recursive: true); }
    }

    [Fact]
    public void ListedFormsAreTheFormsAsWrittenInTheDefaultVernacularAloneAndBlankIsNull()
    {
        var lexicon = FwdataLexicon.Read(Synthetic(), withForms: false);

        Assert.NotNull(lexicon.VernacularWritingSystem);
        Assert.Equal(lexicon.Allomorphs.Count, lexicon.ListedForms.Count);
        Assert.Contains("-han", lexicon.ListedForms.Values);
        Assert.Contains("-solo", lexicon.ListedForms.Values);
        Assert.Contains("-ko", lexicon.ListedForms.Values);
        Assert.DoesNotContain("segundo", lexicon.ListedForms.Values);
        Assert.True(lexicon.ListedForms.Values.Count(form => form is null) >= 3);
    }

    [Fact]
    public void TheCatalogNamesTheFileItReadAndWhetherItIsTheGrammarStatesOwn()
    {
        var path = Synthetic();

        var own = MorphCatalog.Load(null, path, out _)!;
        var project = MorphCatalog.Load(path, MachineScope.Scratch("state.json"), out _)!;

        Assert.Equal((path, true), (own.File, own.FromParseState));
        Assert.Equal((path, false), (project.File, project.FromParseState));
        Assert.NotEmpty(own.AnalysisWritingSystems);
    }

    [Fact]
    public void ApprovedAnalysesMatchHumanApprovalsAndExcludeDisapprovedAndNonHumanAgents()
    {
        string path;
        string kaonKey = "", labaKey = "", disapprovedKey = "", overriddenKey = "", assistantKey = "";
        using (var cache = pristine.NewScratch())
        {
            var services = cache.ServiceLocator;
            var vern = cache.DefaultVernWs;
            var anal = cache.DefaultAnalWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entryFactory = services.GetInstance<ILexEntryFactory>();
                var stemFactory = services.GetInstance<IMoStemAllomorphFactory>();
                var msaFactory = services.GetInstance<IMoStemMsaFactory>();
                var wordformFactory = services.GetInstance<IWfiWordformFactory>();
                var analysisFactory = services.GetInstance<IWfiAnalysisFactory>();
                var bundleFactory = services.GetInstance<IWfiMorphBundleFactory>();
                var agentFactory = services.GetInstance<ICmAgentFactory>();
                var inflTypeFactory = services.GetInstance<ILexEntryInflTypeFactory>();

                (IMoForm Form, IMoMorphSynAnalysis Msa) Entry(string text)
                {
                    var entry = entryFactory.Create();
                    var form = stemFactory.Create();
                    entry.LexemeFormOA = form;
                    form.Form.set_String(vern, text);
                    var msa = msaFactory.Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    return (form, msa);
                }
                var kaon = Entry("kaon");
                var laba = Entry("laba");
                var mu = Entry("mu");
                var ba = Entry("ba");
                var infl = inflTypeFactory.Create();
                cache.LangProject.LexDbOA.VariantEntryTypesOA.PossibilitiesOS.Add(infl);

                var otherHuman = agentFactory.Create();
                cache.LangProject.AnalyzingAgentsOC.Add(otherHuman);
                otherHuman.Human = true;
                otherHuman.Name.set_String(anal, "other linguist");

                var assistant = agentFactory.Create();
                cache.LangProject.AnalyzingAgentsOC.Add(assistant);
                assistant.Human = false;
                assistant.Name.set_String(anal, "Motif assistant");

                IWfiAnalysis AddAnalysis(IWfiWordform wordform, (IMoForm Form, IMoMorphSynAnalysis Msa) morph, ILexEntryInflType? inflType = null)
                {
                    var analysis = analysisFactory.Create();
                    wordform.AnalysesOC.Add(analysis);
                    var bundle = bundleFactory.Create();
                    analysis.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = morph.Form;
                    bundle.MsaRA = morph.Msa;
                    bundle.InflTypeRA = inflType;
                    return analysis;
                }
                string Key((IMoForm Form, IMoMorphSynAnalysis Msa) morph, ILexEntryInflType? inflType = null) =>
                    ApprovedAnalysisKey.Of([(morph.Form.Guid.ToString("D"), morph.Msa.Guid.ToString("D"), inflType?.Guid.ToString("D"))]);

                var kaonWord = wordformFactory.Create(TsStringUtils.MakeString("k\u00e1on", vern));
                var kaonApproved = AddAnalysis(kaonWord, kaon, infl);
                cache.LangProject.DefaultUserAgent.SetEvaluation(kaonApproved, Opinions.approves);
                kaonKey = Key(kaon, infl);
                var kaonDisapproved = AddAnalysis(kaonWord, laba);
                cache.LangProject.DefaultUserAgent.SetEvaluation(kaonDisapproved, Opinions.disapproves);
                disapprovedKey = Key(laba);
                _ = AddAnalysis(kaonWord, mu);

                var labaWord = wordformFactory.Create(TsStringUtils.MakeString("laba", vern));
                var labaApproved = AddAnalysis(labaWord, laba);
                otherHuman.SetEvaluation(labaApproved, Opinions.approves);
                labaKey = Key(laba);

                var muWord = wordformFactory.Create(TsStringUtils.MakeString("mu", vern));
                var muConflict = AddAnalysis(muWord, mu);
                otherHuman.SetEvaluation(muConflict, Opinions.approves);
                cache.LangProject.DefaultUserAgent.SetEvaluation(muConflict, Opinions.disapproves);
                overriddenKey = Key(mu);

                var baWord = wordformFactory.Create(TsStringUtils.MakeString("ba", vern));
                var baAssistant = AddAnalysis(baWord, ba);
                assistant.SetEvaluation(baAssistant, Opinions.approves);
                assistantKey = Key(ba);
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
            var expected = SIL.Motif.Host.HandAnalysis.ApprovedReadingSet.Read(cache);
            var lexicon = FwdataLexicon.Read(path, withForms: false);

            Assert.Contains(kaonKey, lexicon.ApprovedAnalyses["k\u00e1on".Normalize(NormalizationForm.FormC)]);
            Assert.DoesNotContain(disapprovedKey, lexicon.ApprovedAnalyses["k\u00e1on".Normalize(NormalizationForm.FormC)]);
            Assert.Contains(labaKey, lexicon.ApprovedAnalyses["laba"]);
            Assert.False(lexicon.ApprovedAnalyses.ContainsKey("mu"));
            Assert.False(lexicon.ApprovedAnalyses.ContainsKey("ba"));
            Assert.DoesNotContain(overriddenKey, lexicon.ApprovedAnalyses.Values.SelectMany(set => set));
            Assert.DoesNotContain(assistantKey, lexicon.ApprovedAnalyses.Values.SelectMany(set => set));
            foreach (var fact in expected.Analyses)
            {
                var nfc = fact.FormIn(cache.ServiceLocator.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs))!.Normalize(NormalizationForm.FormC);
                var expectedKey = ApprovedAnalysisKey.Of(fact.Bundles.Select(bundle => (bundle.MorphId?.ToString("D"), bundle.MsaId?.ToString("D"), bundle.InflTypeId?.ToString("D"))));
                Assert.Contains(expectedKey, lexicon.ApprovedAnalyses[nfc]);
            }
        }
    }

    [Fact]
    public void AGlossStoredDecomposedReadsAsLibLcmReadsIt()
    {
        var copy = CopyOf(Synthetic());
        try
        {
            var original = File.ReadAllText(copy);
            Assert.Contains(">eat \u00e9<", original);
            File.WriteAllText(copy, original.Replace(">eat \u00e9<", ">eat e\u0301<", StringComparison.Ordinal));
            AssertParity(copy);
        }
        finally { Directory.Delete(Path.GetDirectoryName(copy)!, recursive: true); }
    }

    // A project is its folder: the writing systems LibLCM reads sit beside the file.
    private static string CopyOf(string path)
    {
        var target = Directory.CreateTempSubdirectory("parity-copy").FullName;
        foreach (var directory in Directory.EnumerateDirectories(Path.GetDirectoryName(path)!, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(Path.GetDirectoryName(path)!, directory)));
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(Path.GetDirectoryName(path)!, file)));
        return Path.Combine(target, Path.GetFileName(path));
    }

    [Fact]
    public void AProjectOfAnotherModelVersionIsRefusedByNameWithNoLibLcmLoad()
    {
        var path = Synthetic();
        var older = CopyOf(path);
        try
        {
            File.WriteAllText(older, File.ReadAllText(path).Replace("version=\"7000072\"", "version=\"7000071\"", StringComparison.Ordinal));
            Assert.Throws<UnsupportedModelVersionException>(() => FwdataLexicon.Read(older, withForms: false));
            Assert.Null(MorphCatalog.Load(older, null, out var failure, withForms: true));
            Assert.Contains("7000071", failure);
            Assert.Contains("open it in FieldWorks", failure);
            File.WriteAllText(older, File.ReadAllText(path).Replace("version=\"7000072\"", "version=\"7000073\"", StringComparison.Ordinal));
            Assert.Null(MorphCatalog.Load(older, null, out failure, withForms: true));
            Assert.Contains("newer", failure);
            Assert.DoesNotContain("open it in FieldWorks", failure);
        }
        finally { Directory.Delete(Path.GetDirectoryName(older)!, recursive: true); }
    }

    [Fact]
    public void AControlCharacterWrittenAsAReferenceIsKeptByTheStreamedReader()
    {
        var path = Synthetic();
        var copy = CopyOf(path);
        try
        {
            File.WriteAllText(copy, File.ReadAllText(path).Replace(">nominal<", ">nomi&#x1F;nal<", StringComparison.Ordinal));
            // LibLCM throws inside its own reader on this character, so only the streamed reader is checked.
            Assert.Contains("nomi\u001Fnal", FwdataLexicon.Read(copy, false).Analyses.Select(row => row.Senses.SelectMany(sense => sense.Glosses.Values).FirstOrDefault(gloss => gloss is not null) ?? ""));
        }
        finally { Directory.Delete(Path.GetDirectoryName(copy)!, recursive: true); }
    }

    [Fact]
    public void ABusyFileIsReadOnceItIsFreeAgain()
    {
        var path = Synthetic();
        var folder = Directory.CreateTempSubdirectory("busy-file").FullName;
        try
        {
            var copy = Path.Combine(folder, "busy.fwdata");
            File.Copy(path, copy);
            var gone = copy + ".away";
            File.Move(copy, gone);
            var waits = 0;
            // The file comes back during the first wait, so no clock decides the outcome.
            var lexicon = FwdataLexicon.Read(copy, withForms: false, () => { waits++; File.Move(gone, copy); });
            Assert.True(lexicon.Analyses.Count > 0);
            Assert.Equal(1, waits);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void ASenselessComplexFormReadsItsEntryRefComponents()
    {
        string path, mainGuid = "", complexGuid = "";
        using (var cache = pristine.NewScratch())
        {
            var services = cache.ServiceLocator;
            var vern = cache.DefaultVernWs;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var main = services.GetInstance<ILexEntryFactory>().Create();
                var mainForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
                main.LexemeFormOA = mainForm;
                mainForm.Form.set_String(vern, "kaon");
                main.MorphoSyntaxAnalysesOC.Add(services.GetInstance<IMoStemMsaFactory>().Create());
                mainGuid = main.Guid.ToString("D");

                var complex = services.GetInstance<ILexEntryFactory>().Create();
                var complexForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
                complex.LexemeFormOA = complexForm;
                complexForm.Form.set_String(vern, "kaonkaon");
                var entryRef = services.GetInstance<ILexEntryRefFactory>().Create();
                complex.EntryRefsOS.Add(entryRef);
                entryRef.RefType = LexEntryRefTags.krtComplexForm;
                entryRef.ComponentLexemesRS.Add(main);
                complexGuid = complex.Guid.ToString("D");
            });
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }

        var lexicon = FwdataLexicon.Read(path, withForms: true);
        var entry = lexicon.Forms!.Entry(complexGuid)!;
        Assert.Contains(mainGuid, entry.VariantTargets!, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheLaneProjectsReadAsLibLcmReadsThem()
    {
        var folder = Environment.GetEnvironmentVariable(RealProjects);
        if (string.IsNullOrEmpty(folder)) return;
        foreach (var path in Directory.EnumerateFiles(folder, "*.fwdata")) AssertParity(path);
    }

    // The oracle: the catalog as LibLCM reads it from an open project.
    private static MorphCatalog LibLcmCatalog(LcmCache cache) => MorphCatalog.From(
        from entry in cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
        from msa in entry.MorphoSyntaxAnalysesOC
        let sense = entry.AllSenses.FirstOrDefault(candidate => candidate.MorphoSyntaxAnalysisRA == msa) ?? entry.SensesOS.FirstOrDefault()
        let gloss = sense?.Gloss?.BestAnalysisAlternative?.Text
        select (msa.Guid.ToString("D"), entry.Guid.ToString("D"), MorphCatalog.KindOf(msa.ClassName), string.IsNullOrWhiteSpace(gloss) || gloss == "***" ? null : gloss))
        .WithCategories(
            from msa in cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            let classes = RootClassesOf(msa.PartOfSpeechRA)
            where classes.Count > 0
            select (msa.Guid.ToString("D"), (IReadOnlyList<string>)classes),
            from category in cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().AllInstances()
            select new LexiconCategory(Text(category.Name.BestAnalysisAlternative), Text(category.Abbreviation.BestAnalysisAlternative)));

    private static string? Text(ITsString text) => string.IsNullOrWhiteSpace(text?.Text) || text.Text == "***" ? null : text.Text;

    private static List<string> RootClassesOf(IPartOfSpeech? category)
    {
        var names = new List<string>();
        for (ICmObject? at = category; at is IPartOfSpeech pos; at = pos.Owner)
        {
            if (Text(pos.Name.BestAnalysisAlternative) is { } name) names.Add(name);
            if (Text(pos.Abbreviation.BestAnalysisAlternative) is { } abbreviation) names.Add(abbreviation);
        }
        return names;
    }

    private static void AssertParity(string path)
    {
        var streamed = MorphCatalog.FromFwdata(path, withForms: true);
        using var read = BaselineReadCache.Open(path);
        var oracle = LibLcmCatalog(read.Cache);
        var entries = read.Cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances().ToList();
        Assert.Equal(oracle.Analyses, streamed.Analyses);
        Assert.True(streamed.Analyses > 0);
        Assert.Equal(oracle.CategoryNames().Order(StringComparer.Ordinal), streamed.CategoryNames().Order(StringComparer.Ordinal));
        var specs = new List<string>();
        foreach (var entry in entries)
        {
            var id = entry.Guid.ToString("D");
            Assert.Equal(oracle.HasEntry(id), streamed.HasEntry(id));
            foreach (var msa in entry.MorphoSyntaxAnalysesOC)
            {
                var expected = oracle.Of(msa.Guid.ToString("D"));
                var actual = streamed.Of(msa.Guid.ToString("D"));
                Assert.Equal((expected?.Entry, expected?.Kind), (actual?.Entry, actual?.Kind));
                // The streamed gloss never borrows, so it is LibLCM's or absent.
                if (actual?.Gloss is { } gloss) Assert.Equal(expected!.Gloss, gloss);
                Assert.Equal(entry.AllSenses.Where(sense => sense.MorphoSyntaxAnalysisRA == msa).Select(sense => (sense.Guid.ToString("D"), (string?)sense.LexSenseOutline.Text)),
                    actual?.Senses?.Select(sense => (sense.Id, sense.Outline)) ?? []);
                Assert.Equal(oracle.RootClassesOf(msa.Guid.ToString("D")), streamed.RootClassesOf(msa.Guid.ToString("D")));
                specs.Add(id + ":" + msa.Guid.ToString("D"));
                specs.Add(msa.Guid.ToString("D"));
            }
            specs.Add(id);
            foreach (var sense in entry.AllSenses) specs.Add(sense.Guid.ToString("D"));
            foreach (var form in entry.AllAllomorphs) specs.Add(form.Guid.ToString("D"));
            specs.Add("entry-not-an-entry");
            if (entry.HeadWord?.Text is { } head) specs.Add(head);
            foreach (var form in entry.AllAllomorphs)
                foreach (var ws in form.Form.AvailableWritingSystemIds)
                    if (form.Form.get_String(ws)?.Text is { Length: > 0 } text) specs.Add(text.Normalize(NormalizationForm.FormC));
        }
        var forms = streamed.Forms!;
        var byGuid = forms.Entries.ToDictionary(entry => entry.Guid);
        foreach (var entry in entries) Assert.Equal(entry.HeadWord?.Text ?? entry.Guid.ToString("D"), byGuid[entry.Guid.ToString("D")].HeadWord);
        var distinct = specs.Distinct().ToList();
        // A very large project gets an even sample of form lookups, which are quadratic against LibLCM.
        var step = distinct.Count > 30000 ? distinct.Count / 1500 : 1;
        foreach (var spec in distinct.Where((_, index) => index % step == 0))
            foreach (var asRoot in new[] { true, false })
            {
                var want = FormsMorphemeResolver.Resolve(read.Cache, spec, asRoot);
                var got = forms.Resolve(spec, asRoot);
                Assert.Equal(want.Morpheme, got.Morpheme);
                Assert.Equal(want.Refusal?.Code, got.Refusal?.Code);
                Assert.Equal(want.Refusal?.Message, got.Refusal?.Message);
            }
    }
}
