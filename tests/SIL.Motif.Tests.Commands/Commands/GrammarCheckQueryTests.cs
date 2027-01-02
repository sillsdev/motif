using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Generator;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Contract.Model;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins how grammar-health report diagnostics become Motif findings.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GrammarCheckQueryTests : IClassFixture<GrammarCheckQueryTests.Snapshots>, IDisposable
{
    public sealed class Snapshots : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-grammar-check-query-");
        private readonly CapturedSnapshot _capturedPristine;
        private readonly CapturedSnapshot _normalizedFeature;

        internal string SpecGuid { get; }
        internal string FeatStrucGuid { get; }
        internal string MsaId { get; }

        public Snapshots(PristineProjectFixture pristine)
        {
            _capturedPristine = BuildSnapshot(pristine, Path.Combine(_root, "pristine"), _ => { });

            string specGuid = "", featStrucGuid = "", msaId = "";
            _normalizedFeature = BuildSnapshot(pristine, Path.Combine(_root, "normalized-feature"), fwDataPath =>
            {
                var loader = new FwDataProjectLoader();
                using var cache = loader.LoadPrivateCache(fwDataPath);
                var services = cache.ServiceLocator;
                var msa = (IMoStemMsa)services.GetInstance<ILexEntryRepository>()
                    .GetObject(pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.First();
                IFsClosedValue spec = null!;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    msa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                    spec = services.GetInstance<IFsClosedValueFactory>().Create();
                    msa.MsFeaturesOA.FeatureSpecsOC.Add(spec);
                });
                specGuid = spec.Guid.ToString("D");
                featStrucGuid = msa.MsFeaturesOA.Guid.ToString("D");
                msaId = msa.Guid.ToString("D");
                loader.SavePrivate(cache);
            });
            SpecGuid = specGuid;
            FeatStrucGuid = featStrucGuid;
            MsaId = msaId;
        }

        internal string RestoreCapturedPristine() => _capturedPristine.Restore();

        internal string RestoreNormalizedFeature() => _normalizedFeature.Restore();

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }

        private static CapturedSnapshot BuildSnapshot(
            PristineProjectFixture pristine, string baseDir, Action<string> mutate)
        {
            var workDir = Path.Combine(baseDir, "work");
            var snapshotDir = Path.Combine(baseDir, "snapshot");
            var stagingDir = snapshotDir + ".staging";
            var projectDir = Path.Combine(workDir, "project", NewLangProjFixture.ProjectName);
            var managedRoot = Path.Combine(workDir, "managed");
            var fwDataPath = Path.Combine(projectDir, NewLangProjFixture.ProjectName + ".fwdata");

            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(managedRoot);
            var templateFwData = pristine.CopyProjectFile();
            CopyDirectory(Path.GetDirectoryName(templateFwData)!, projectDir);

            mutate(fwDataPath);

            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);

            // Checkpoint and quiesce before snapshotting so SQLite state is complete on disk.
            CheckpointAndQuiesceAllDatabases(workDir);
            try
            {
                CopyDirectory(workDir, stagingDir);
                Directory.Move(stagingDir, snapshotDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
            return new CapturedSnapshot(workDir, snapshotDir, fwDataPath);
        }
    }

    private sealed class CapturedSnapshot(string workDir, string snapshotDir, string fwDataPath)
    {
        public string Restore()
        {
            // Collect existing DB paths before deleting workDir so orphan sidecars are cleared safely.
            var previousDbs = CollectDatabasePaths(workDir);
            QuiesceAllDatabases(workDir);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var db in previousDbs)
                StoreFiles.DeleteOrphanSidecars(db);
            CopyDirectory(snapshotDir, workDir);
            return fwDataPath;
        }
    }

    private readonly PristineProjectFixture _pristine;
    private readonly Snapshots _snapshots;
    private readonly string _managedRootsParent =
        MachineScope.Scratch("SIL.Motif.GrammarCheckQueryTests", Guid.NewGuid().ToString("N"));

    public GrammarCheckQueryTests(PristineProjectFixture pristine, Snapshots snapshots)
    {
        _pristine = pristine;
        _snapshots = snapshots;
        Directory.CreateDirectory(_managedRootsParent);
    }

    public void Dispose()
    {
        QuiesceAllDatabases(_managedRootsParent);
        TryDeleteDirectory(_managedRootsParent);
    }

    private static string[] CollectDatabasePaths(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        var paths = new System.Collections.Generic.List<string>();
        paths.AddRange(Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories));
        paths.AddRange(Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories));
        return paths.ToArray();
    }

    private static void CheckpointAndQuiesceAllDatabases(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
        {
            TryQuiesce(db);
            MotifDatabase.CheckpointHeldExclusively(db);
        }
        foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
            TryQuiesce(db);
    }

    private static void QuiesceAllDatabases(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                TryQuiesce(db);
            foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
                TryQuiesce(db);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryQuiesce(string storePath)
    {
        try { StoreFiles.Quiesce(storePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(destinationDir, name), overwrite: true);
        }
        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destinationDir, Path.GetFileName(dir)));
    }

    [Fact]
    public void EmptyRequiredSlotIsAStoredWarningUntilAnAffixIsAssigned()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid categoryGuid;
        Guid slotGuid;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            IPartOfSpeech category = null!;
            IMoInflAffixTemplate template = null!;
            IMoInflAffixSlot slot = null!;
            IMoInflAffixSlot optionalSlot = null!;
            IMoInflAffixSlot unattachedSlot = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                category = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                category.Name.set_String(cache.DefaultAnalWs, "Verb");
                template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
                category.AffixTemplatesOS.Add(template);
                template.Name.set_String(cache.DefaultAnalWs, "Conjugation");
                slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(slot);
                slot.Name.set_String(cache.DefaultAnalWs, "Tense");
                template.SuffixSlotsRS.Add(slot);
                optionalSlot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(optionalSlot);
                optionalSlot.Name.set_String(cache.DefaultAnalWs, "Optional aspect");
                optionalSlot.Optional = true;
                template.SuffixSlotsRS.Add(optionalSlot);
                unattachedSlot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(unattachedSlot);
                unattachedSlot.Name.set_String(cache.DefaultAnalWs, "Unused");
            });
            categoryGuid = category.Guid;
            slotGuid = slot.Guid;
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var before = Check(fwDataPath);
        var warning = Assert.Single(before.Findings, item => item.Code == GrammarFindingCodes.RequiredSlotEmpty);
        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Contains("Conjugation", warning.Description, StringComparison.Ordinal);
        Assert.Contains("Verb", warning.Description, StringComparison.Ordinal);
        Assert.Contains("Tense", warning.Description, StringComparison.Ordinal);
        Assert.Contains("FieldWorks and PanGloss currently treat an empty required slot as optional",
            warning.Explanation, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(slotGuid).Value, Assert.Single(warning.Subject).ObjectId);
        Assert.Equal(GrammarFindingCodes.RequiredSlotEmpty,
            Assert.Single(before.Summary, item => item.Code == GrammarFindingCodes.RequiredSlotEmpty).Code);
        var stored = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        Assert.Contains(stored.Value!.Check!.Findings, item => item.Code == GrammarFindingCodes.RequiredSlotEmpty);
        var warnings = WarningsCommand.Warnings(new WarningsRequest(fwDataPath));
        Assert.True(warnings.Succeeded, warnings.Refusal?.Message);
        Assert.Contains(warnings.Value!.Findings, item => item.Code == GrammarFindingCodes.RequiredSlotEmpty);

        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            var category = (IPartOfSpeech)services.GetInstance<ICmObjectRepository>().GetObject(categoryGuid);
            var slot = (IMoInflAffixSlot)services.GetInstance<ICmObjectRepository>().GetObject(slotGuid);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>()
                    .GetObject(MoMorphTypeTags.kguidMorphSuffix);
                var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = category;
                msa.SlotsRC.Add(slot);
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        Assert.DoesNotContain(Check(fwDataPath).Findings,
            item => item.Code == GrammarFindingCodes.RequiredSlotEmpty);
    }

    [Fact]
    public void AStoredNegatedFeatureValueIsAWarningThatNamesItAndWhatToDo()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid negatedGuid;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            var msa = (IMoStemMsa)services.GetInstance<ILexEntryRepository>()
                .GetObject(_pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.First();
            IFsNegatedValue negated = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "gender");
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, "masculine");
                msa.MsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                negated = services.GetInstance<IFsNegatedValueFactory>().Create();
                msa.MsFeaturesOA.FeatureSpecsOC.Add(negated);
                negated.FeatureRA = feature;
                negated.ValueRA = value;
            });
            negatedGuid = negated.Guid;
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var warning = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.NegatedFeatureValue);
        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Contains("'gender'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("not masculine", warning.Description, StringComparison.Ordinal);
        Assert.Contains("FieldWorks' parser loader throws", warning.Explanation, StringComparison.Ordinal);
        Assert.Contains("compose-remove-feature-value", warning.Guidance, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(negatedGuid).Value, Assert.Single(warning.Subject).ObjectId);
        Assert.Equal(1, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.NegatedFeatureValue).Count);
        var warnings = WarningsCommand.Warnings(new WarningsRequest(fwDataPath));
        Assert.True(warnings.Succeeded, warnings.Refusal?.Message);
        Assert.Contains(warnings.Value!.Findings, item => item.Code == GrammarFindingCodes.NegatedFeatureValue);
    }

    [Fact]
    public void ANegatedValueOnADerivationalAffixPointsToTheRemoveCommand()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.MsFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.MsFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "gender");
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, "masculine");
                var msa = services.GetInstance<IMoDerivAffMsaFactory>().Create();
                services.GetInstance<ILexEntryRepository>().GetObject(_pristine.Seed.FirstEntryId)
                    .MorphoSyntaxAnalysesOC.Add(msa);
                msa.ToMsFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var negated = services.GetInstance<IFsNegatedValueFactory>().Create();
                msa.ToMsFeaturesOA.FeatureSpecsOC.Add(negated);
                negated.FeatureRA = feature;
                negated.ValueRA = value;
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var warning = Assert.Single(Check(fwDataPath).Findings,
            item => item.Code == GrammarFindingCodes.NegatedFeatureValue);

        Assert.Contains("compose-remove-feature-value", warning.Guidance, StringComparison.Ordinal);
        Assert.DoesNotContain("has no command", warning.Guidance, StringComparison.Ordinal);
    }

    [Fact]
    public void ANegatedValueInANaturalClassNamesTheClassAndSaysMotifHasNoCommandForIt()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.PhFeatureSystemOA ??= services.GetInstance<IFsFeatureSystemFactory>().Create();
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "voice");
                var value = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                value.Name.set_String(cache.DefaultAnalWs, "voiced");
                var naturalClass = services.GetInstance<IPhNCFeaturesFactory>().Create();
                cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
                naturalClass.Name.set_String(cache.DefaultAnalWs, "Obstruents");
                naturalClass.FeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
                var negated = services.GetInstance<IFsNegatedValueFactory>().Create();
                naturalClass.FeaturesOA.FeatureSpecsOC.Add(negated);
                negated.FeatureRA = feature;
                negated.ValueRA = value;
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var warning = Assert.Single(Check(fwDataPath).Findings,
            item => item.Code == GrammarFindingCodes.NegatedFeatureValue);

        Assert.Contains("natural class 'Obstruents'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("Motif has no command that removes a negated value", warning.Guidance,
            StringComparison.Ordinal);
        Assert.DoesNotContain("FsFeatStruc", warning.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void ADerivationalAffixWithAFromClassAndNoToClassIsAWarningNamingTheClassItKeeps()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid msaGuid;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            IMoDerivAffMsa msa = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var category = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                category.Name.set_String(cache.DefaultAnalWs, "Verb");
                var inflectionClass = services.GetInstance<IMoInflClassFactory>().Create();
                category.InflectionClassesOC.Add(inflectionClass);
                inflectionClass.Name.set_String(cache.DefaultAnalWs, "VC-A");
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var form = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                entry.LexemeFormOA = form;
                form.Form.set_String(cache.DefaultVernWs, "ish");
                msa = services.GetInstance<IMoDerivAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.FromPartOfSpeechRA = category;
                msa.ToPartOfSpeechRA = category;
                msa.FromInflectionClassRA = inflectionClass;
            });
            msaGuid = msa.Guid;
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var warning = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.DerivedStemKeepsFromClass);
        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Contains("'ish'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("'VC-A'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("toInflectionClass", warning.Guidance, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(msaGuid).Value, Assert.Single(warning.Subject).ObjectId);
        Assert.Equal(1, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.DerivedStemKeepsFromClass).Count);
    }

    [Fact]
    public void ApprovedAnalysesWithAnEmptyOrHalfEmptyBundleAreWarningsNamingWordAnalysisAndBundleButAWholeOneIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid emptyId = default, noMsaId = default, noMorphId = default, wholeId = default;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            var seed = _pristine.Seed;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var entry = services.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
                var msa = entry.MorphoSyntaxAnalysesOC.First();
                var wordform = services.GetInstance<IWfiWordformFactory>()
                    .Create(SIL.LCModel.Core.Text.TsStringUtils.MakeString("ndig", cache.DefaultVernWs));
                IWfiAnalysis Approved(Action<IWfiMorphBundle> fill)
                {
                    var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
                    analysis.MorphBundlesOS.Add(bundle);
                    fill(bundle);
                    cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
                    return analysis;
                }
                emptyId = Approved(_ => { }).Guid;
                noMsaId = Approved(bundle => bundle.MorphRA = entry.LexemeFormOA).Guid;
                noMorphId = Approved(bundle => bundle.MsaRA = msa).Guid;
                wholeId = Approved(bundle => { bundle.MorphRA = entry.LexemeFormOA; bundle.MsaRA = msa; }).Guid;
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var warnings = check.Findings.Where(item => item.Code == GrammarFindingCodes.StoredAnalysisBundleIncomplete).ToArray();
        Assert.Equal(3, warnings.Length);
        string Text(Guid id) => Assert.Single(warnings, item => item.Subject[0].ObjectId == CanonicalId.FromGuid(id).Value).Description;
        Assert.Contains("'ndig'", Text(emptyId), StringComparison.Ordinal);
        Assert.Contains("bundle 1 of 1 is empty (no Morph and no MSA)", Text(emptyId), StringComparison.Ordinal);
        Assert.Contains("bundle 1 of 1 has no MSA", Text(noMsaId), StringComparison.Ordinal);
        Assert.Contains("bundle 1 of 1 has no Morph", Text(noMorphId), StringComparison.Ordinal);
        Assert.DoesNotContain(warnings, item => item.Subject[0].ObjectId == CanonicalId.FromGuid(wholeId).Value);
        Assert.Contains("compose-edit-analysis-decision", warnings[0].Guidance, StringComparison.Ordinal);
        Assert.Equal(3, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.StoredAnalysisBundleIncomplete).Count);

        var off = AssertOutcome(GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath, StoredAnalyses: StoredAnalysisComparison.Off),
            new FakeInvoker { Respond = _ => new PanGlossOutcome.Completed(GrammarHealthReports.With(), string.Empty, TimeSpan.Zero) },
            CancellationToken.None));
        Assert.DoesNotContain(off.Findings, item => item.Code == GrammarFindingCodes.StoredAnalysisBundleIncomplete);
    }

    [Theory]
    [InlineData("partial", true)]
    [InlineData("all-specified", false)]
    [InlineData("none-specified", false)]
    public void AFeatureClassMatchingPhonemesThatLackItsFeatureIsAWarningOnlyWhenTheInventoryIsPartlySpecified(string mode, bool warns)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var phonemes = AddPhonemes(cache, "a", "b", "c", "d");
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var feature = services.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
                feature.Name.set_String(cache.DefaultAnalWs, "voice");
                var plus = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(plus);
                var minus = services.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(minus);
                void Give(IFsFeatStruc? existing, Action<IFsFeatStruc> attach, IFsSymFeatVal value)
                {
                    var structure = services.GetInstance<IFsFeatStrucFactory>().Create();
                    attach(structure);
                    var spec = services.GetInstance<IFsClosedValueFactory>().Create();
                    structure.FeatureSpecsOC.Add(spec);
                    spec.FeatureRA = feature;
                    spec.ValueRA = value;
                }
                var carrying = mode switch { "partial" => new[] { "a", "b" }, "all-specified" => new[] { "a", "b", "c", "d" }, _ => [] };
                foreach (var spelling in carrying)
                    Give(null, structure => phonemes[spelling].FeaturesOA = structure, spelling == "b" ? minus : plus);
                var naturalClass = services.GetInstance<IPhNCFeaturesFactory>().Create();
                cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
                naturalClass.Name.set_String(cache.DefaultAnalWs, "Voiced");
                Give(null, structure => naturalClass.FeaturesOA = structure, plus);
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var findings = check.Findings.Where(item => item.Code == GrammarFindingCodes.NaturalClassMatchesUnspecifiedPhonemes).ToArray();
        if (!warns)
        {
            Assert.Empty(findings);
            Assert.DoesNotContain(check.Summary, item => item.Code == GrammarFindingCodes.NaturalClassMatchesUnspecifiedPhonemes);
            return;
        }
        var finding = Assert.Single(findings);
        Assert.Equal(GrammarDiagnosticLevel.Warning, finding.Severity);
        Assert.Contains("'Voiced'", finding.Description, StringComparison.Ordinal);
        Assert.Contains("'voice'", finding.Description, StringComparison.Ordinal);
        Assert.Contains("matches 2 of 4 phonemes", finding.Description, StringComparison.Ordinal);
        Assert.Contains("'c', 'd'", finding.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("'b'", finding.Description, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.NaturalClassMatchesUnspecifiedPhonemes).Count);
    }

    [Fact]
    public void AnAffixTemplateWithNoSlotIsAWarningNamingItAndTheComposerThatAddsASlot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid templateGuid;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            IMoInflAffixTemplate template = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var category = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                category.Name.set_String(cache.DefaultAnalWs, "Adjective");
                template = services.GetInstance<IMoInflAffixTemplateFactory>().Create();
                category.AffixTemplatesOS.Add(template);
                template.Name.set_String(cache.DefaultAnalWs, "Bare");
            });
            templateGuid = template.Guid;
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var warning = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.TemplateHasNoSlots);
        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Contains("'Bare'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("compose-author-affix-slot", warning.Guidance, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(templateGuid).Value, Assert.Single(warning.Subject).ObjectId);
    }

    [Theory]
    [InlineData("HC", false, true)]
    [InlineData("XAmple", false, false)]
    [InlineData("HC", true, false)]
    public void AFormWithALetterNoPhonemeSpellsIsReportedOnlyWhereHermitCrabWouldDropIt(
        string parser, bool acceptUnspecified, bool reported)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        HermitCrabProject.Use(fwDataPath, _pristine.Seed.SecondEntryId, parser, acceptUnspecified);
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        var warnings = check.Findings.Where(item => item.Code == GrammarFindingCodes.FormDroppedByHermitCrab).ToArray();
        if (!reported)
        {
            Assert.Empty(warnings);
            return;
        }
        var warning = Assert.Single(warnings);
        Assert.StartsWith("Stems: 1, affixes: 0 spelled with 'Q' (U+0051)", warning.Description, StringComparison.Ordinal);
        Assert.Contains(HermitCrabProject.Unreadable, warning.Description, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(_pristine.Seed.SecondEntryId).Value,
            Assert.Single(warning.Subject).ObjectId);
    }

    [Fact]
    public void FeaturedLowercasePhonemesNeedBothTitlecaseAndUppercaseAliasesOnTheSamePhone()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid ngId;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var phones = AddPhonemes(cache, "c", "ng", "a", "á", "/", "x");
            ngId = phones["ng"].Guid;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var feature = cache.ServiceLocator.GetInstance<IFsClosedFeatureFactory>().Create();
                cache.LangProject.PhFeatureSystemOA.FeaturesOC.Add(feature);
                var value = cache.ServiceLocator.GetInstance<IFsSymFeatValFactory>().Create();
                feature.ValuesOC.Add(value);
                foreach (var phone in phones.Values.Where(phone => phone != phones["x"]))
                {
                    phone.FeaturesOA = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create();
                    var spec = cache.ServiceLocator.GetInstance<IFsClosedValueFactory>().Create();
                    phone.FeaturesOA.FeatureSpecsOC.Add(spec);
                    spec.FeatureRA = feature;
                    spec.ValueRA = value;
                }
                foreach (var (lower, alias) in new[] { ("c", "C"), ("ng", "Ng"), ("a", "A") })
                {
                    var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                    phones[lower].CodesOS.Add(code);
                    code.Representation.set_String(cache.DefaultVernWs, alias);
                }
            });
            loader.SavePrivate(cache);
        }
        Capture(fwDataPath);
        var check = Check(fwDataPath);
        var warnings = check.Findings.Where(item => item.Code == GrammarFindingCodes.PhonemeCaseAliasMissing).ToArray();
        Assert.Equal(2, warnings.Length);
        var ng = Assert.Single(warnings, item => item.Subject.Single().ObjectId == CanonicalId.FromGuid(ngId).Value);
        Assert.Contains("'NG'", ng.Description);
        Assert.DoesNotContain("'Ng'", ng.Description);
        Assert.Contains(warnings, item => item.Description.Contains("A\u0301", StringComparison.Ordinal));
        Assert.All(warnings, warning =>
        {
            Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
            Assert.Contains("compose-edit-phoneme", warning.Guidance);
            Assert.Contains("no phonological features", warning.Explanation);
        });
    }

    [Fact]
    public void ANaturalClassHoldingAPhonemeWithoutACodeIsAWarningNamingBoth()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid nyId;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var phones = AddPhonemes(cache, true, ["a", "ny"]);
            nyId = phones["ny"].Guid;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                phones["ny"].CodesOS.Clear();
                var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
                cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(naturalClass);
                naturalClass.Name.set_String(cache.DefaultAnalWs, "consonants");
                naturalClass.Abbreviation.set_String(cache.DefaultAnalWs, "C");
                naturalClass.SegmentsRC.Add(phones["a"]);
                naturalClass.SegmentsRC.Add(phones["ny"]);
            });
            loader.SavePrivate(cache);
        }
        Capture(fwDataPath);
        var check = Check(fwDataPath);
        var warning = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.NaturalClassMemberWithoutCode);
        Assert.Equal(CanonicalId.FromGuid(nyId).Value, warning.Subject.Single().ObjectId);
        Assert.Contains("'ny'", warning.Description);
        Assert.Contains("'C'", warning.Description);
        Assert.Contains("compose-edit-phoneme", warning.Guidance);
    }

    [Fact]
    public void APhonemeSpelledAsTwoOtherPhonemesIsAWarningButAnUnambiguousDigraphIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid ngGuid;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var ng = AddPhonemes(cache, "n", "g", "ng", "s", "sh", "a");
            ngGuid = ng["ng"].Guid;
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var warning = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.PhonemeSpellingAmbiguous);
        Assert.Contains("'ng'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("'n' + 'g'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("6.3.3", warning.Guidance, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(ngGuid).Value, Assert.Single(warning.Subject).ObjectId);
    }

    [Fact]
    public void APhonemeThatOccursNowhereIsInformationButOneInAFormOrARuleIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid archiphoneme;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var phonemes = AddPhonemes(cache, "N", "m", "k", "z");
            archiphoneme = phonemes["N"].Guid;
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                services.GetInstance<ILexEntryFactory>().Create(
                    services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
                    SIL.LCModel.Core.Text.TsStringUtils.MakeString("kz", cache.DefaultVernWs), "gloss",
                    new SandboxGenericMSA { MsaType = MsaType.kStem });
                var rule = services.GetInstance<IPhRegularRuleFactory>().Create();
                cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
                var context = services.GetInstance<IPhSimpleContextSegFactory>().Create();
                rule.StrucDescOS.Add(context);
                context.FeatureStructureRA = phonemes["m"];
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var finding = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.PhonemeNeverUsed);
        Assert.Equal(GrammarDiagnosticLevel.Information, finding.Severity);
        Assert.Contains("'N'", finding.Description, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(archiphoneme).Value, Assert.Single(finding.Subject).ObjectId);
    }

    [Fact]
    public void AnEnvironmentTheParserCannotReadIsAWarningNamingTheFormButAReadableOneIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid unreadableForm;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, "t", "a");
            var services = cache.ServiceLocator;
            IMoStemAllomorph unreadable = null!;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                unreadable = Stem(cache, "tata", "/ _ +a");
                Stem(cache, "tat", "/ _ a");
            });
            unreadableForm = unreadable.Guid;
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var warning = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.AllomorphEnvironmentIgnoredByParser);
        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Contains("'/ _ +a'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("'tata'", warning.Description, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(unreadableForm).Value, Assert.Single(warning.Subject).ObjectId);
    }

    [Fact]
    public void AFormThatRepeatsTheMaterialItsEnvironmentConditionsOnIsAWarningAndOneThatStopsBeforeItIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        var repeating = Guid.Empty;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, "b", "a", "t", "u", "n", "g");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                repeating = Stem(cache, "batung", "/ _ ng").Guid;
                Stem(cache, "batu", "/ _ ng");
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var warning = Assert.Single(Check(fwDataPath).Findings,
            item => item.Code == GrammarFindingCodes.AllomorphRepeatsEnvironmentMaterial);

        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Contains("'batung'", warning.Description, StringComparison.Ordinal);
        Assert.Contains("already ends with 'ng'", warning.Description, StringComparison.Ordinal);
        Assert.Equal(CanonicalId.FromGuid(repeating).Value, Assert.Single(warning.Subject).ObjectId);
    }

    [Fact]
    public void AnEnvironmentOnAnEntryMarkedDoNotParseIsStillWarnedAbout()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, "t", "a");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                ((ILexEntry)Stem(cache, "tata", "/ _ +a").Owner).DoNotUseForParsing = true);
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);

        Assert.Single(Check(fwDataPath).Findings, item => item.Code == GrammarFindingCodes.AllomorphEnvironmentIgnoredByParser);
    }

    [Fact]
    public void EntryHygieneFlagsContentWordLettersStubsFunctionWordsDuplicatesAndAMisplacedHyphen()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var noun = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
                noun.Name.set_String(cache.DefaultAnalWs, "Noun");
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "a", "Pause word", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "bb", "letter B", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "ang", "subject marker", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "xyz", "=abc", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "x", "thing", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "kaon", "eat", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "balay", "house", null);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "balay", "house", null);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "balay", "house", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphSuffix, "balay", "house", null);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "sa", "see it", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "ma", "the bird", noun);
                LexEntry(cache, MoMorphTypeTags.kguidMorphStem, "y", "thing", noun, doNotParse: true);
                LexEntry(cache, MoMorphTypeTags.kguidMorphPrefix, "-i", "irrealis", null);
                LexEntry(cache, MoMorphTypeTags.kguidMorphSuffix, "an-", "locative", null);
                LexEntry(cache, MoMorphTypeTags.kguidMorphPrefix, "ka-", "stative", null);
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var typed = check.Findings.Where(item => item.Code == GrammarFindingCodes.StemTypedAsContentWord).ToArray();
        Assert.Equal(6, typed.Length);
        Assert.Contains(typed, item => item.Description.Contains("'y'", StringComparison.Ordinal));
        Assert.DoesNotContain(typed, item => item.Description.Contains("'sa'", StringComparison.Ordinal));
        Assert.DoesNotContain(typed, item => item.Description.Contains("kaon", StringComparison.Ordinal));
        Assert.Contains(typed, item => item.Description.Contains("single letter", StringComparison.Ordinal));
        Assert.Contains(typed, item => item.Description.Contains("cross-reference stub", StringComparison.Ordinal));
        Assert.Contains(typed, item => item.Description.Contains("function word", StringComparison.Ordinal));
        Assert.Equal(6, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.StemTypedAsContentWord).Count);
        var duplicate = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.DuplicateEntry);
        Assert.Contains("'balay'", duplicate.Description, StringComparison.Ordinal);
        Assert.Equal(2, duplicate.Subject.Count);
        var hyphens = check.Findings.Where(item => item.Code == GrammarFindingCodes.AffixHyphenOnWrongSide).ToArray();
        Assert.Equal(2, hyphens.Length);
        Assert.Contains(hyphens, item => item.Description.Contains("'-i'", StringComparison.Ordinal) &&
            item.Description.Contains("'i-'", StringComparison.Ordinal));
        Assert.All(new[] { typed[0], duplicate, hyphens[0] }, item => Assert.Equal(GrammarDiagnosticLevel.Warning, item.Severity));
    }

    [Fact]
    public void ManyHygieneFindingsCollapseIntoOneFindingWithTheTotalCount()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                for (var i = 0; i < 25; i++)
                    LexEntry(cache, MoMorphTypeTags.kguidMorphPrefix, "-p" + i, "prefix " + i, null);
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var finding = Assert.Single(check.Findings, item => item.Code == GrammarFindingCodes.AffixHyphenOnWrongSide);
        Assert.Contains("25 findings", finding.Description, StringComparison.Ordinal);
        Assert.InRange(finding.Subject.Count, 1, 5);
        Assert.Equal(25, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.AffixHyphenOnWrongSide).Count);
    }

    [Fact]
    public void ACleanLexiconHasNoHygieneFindings()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();

        var codes = new[] { GrammarFindingCodes.StemTypedAsContentWord, GrammarFindingCodes.DuplicateEntry,
            GrammarFindingCodes.AffixHyphenOnWrongSide };
        Assert.DoesNotContain(Check(fwDataPath).Findings, item => codes.Contains(item.Code));
    }

    private static void LexEntry(LcmCache cache, Guid morphType, string form, string gloss, IPartOfSpeech? category,
        bool doNotParse = false)
    {
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryFactory>().Create(
            services.GetInstance<IMoMorphTypeRepository>().GetObject(morphType),
            SIL.LCModel.Core.Text.TsStringUtils.MakeString("placeholder", cache.DefaultVernWs), gloss,
            category is null
                ? new SandboxGenericMSA { MsaType = MsaType.kUnclassified }
                : new SandboxGenericMSA { MsaType = MsaType.kStem, MainPOS = category });
        entry.LexemeFormOA.Form.set_String(cache.DefaultVernWs, form);
        entry.DoNotUseForParsing = doNotParse;
    }

    [Fact]
    public void ASpellingMadeOfOtherPhonemesIsFoundInAnyPhonemeSetIgnoringDottedCirclesAndSaysItMayBeIntended()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, "t");
            AddPhonemes(cache, "a", "aa", "\u25CCn", "g", "\u25CCng");
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var warnings = Check(fwDataPath).Findings.Where(item => item.Code == GrammarFindingCodes.PhonemeSpellingAmbiguous).ToArray();

        Assert.Contains(warnings, item => item.Description.Contains("'aa'", StringComparison.Ordinal) &&
            item.Description.Contains("If that is intended", StringComparison.Ordinal));
        Assert.Contains(warnings, item => item.Description.Contains("'ng'", StringComparison.Ordinal));
    }

    private static IPhEnvironment Env(LcmCache cache, string pattern)
    {
        var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
        cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        environment.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString(pattern, cache.DefaultVernWs);
        return environment;
    }

    [Fact]
    public void AWholeWordEnvironmentIsAnAdvisoryNamingItsIdAndText_AndOnesWithOtherMaterialAreNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid wholeWord = default;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, true, ["t", "a"]);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var used = Stem(cache, "ta", "/ # t _ a #");
                wholeWord = used.PhoneEnvRC.Single().Guid;
                foreach (var pattern in new[]
                {
                    "/ # [C] _ a #", "/ # t + _ a #", "/ # t . _ a #", "/ # t | _ a #", "/ # t ~ _ a #", "/ # t ( a ) _ a #",
                    "/ t _ #", "/ # _ #", "/ # t _ a", "/ t _ a",
                })
                    used.PhoneEnvRC.Add(Env(cache, pattern));
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var advisory = Assert.Single(check.Advisories, item => item.Code == ComposeAdvisoryCodes.WholeWordEnvironment);
        var hit = Assert.Single(advisory.Objects!);
        Assert.Equal(CanonicalId.FromGuid(wholeWord).Value, hit.Id);
        Assert.Equal("/ # t _ a #", hit.Text);
        Assert.Contains("'/ # t _ a #'", advisory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALiteralStemEnvironmentIsAnAdvisory_WhileCombiningMarksClassesOneSidedBoundariesAndWholeWordsAreNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid tamilPair = default;
        Guid nonBmpPair = default;
        Guid repeated = default;
        Guid withModifier = default;
        Guid wholeWord = default;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, true, ["a", "b", "p", "o", "zz", "ந", "ட", "க"]);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var used = Stem(cache, "ta", "/ ந ட _");
                tamilPair = used.PhoneEnvRC.Single().Guid;
                var bmp = Env(cache, "/ \U00010400 \U00010401 _");
                nonBmpPair = bmp.Guid;
                used.PhoneEnvRC.Add(bmp);
                var rep = Env(cache, "/ a a _");
                repeated = rep.Guid;
                used.PhoneEnvRC.Add(rep);
                var mod = Env(cache, "/ ந \u02D0 ட _");
                withModifier = mod.Guid;
                used.PhoneEnvRC.Add(mod);
                var ww = Env(cache, "/ # a _ b #");
                wholeWord = ww.Guid;
                used.PhoneEnvRC.Add(ww);
                foreach (var pattern in new[]
                {
                    "/ க\u0BCD _",      // consonant + virama (NonSpacingMark) = 1 segment
                    "/ க\u0BBE _",      // consonant + vowel sign (SpacingCombiningMark) = 1 segment
                    "/ a\u20DD _",      // base + EnclosingMark = 1 segment
                    "/ a\u02D0 _",      // base + length mark (ModifierLetter) = 1 segment
                    "/ p\u02B0 _",      // base + aspiration (ModifierLetter) = 1 segment
                    "/ \U00010400 _",   // single non-BMP rune = 1 segment
                    "/ (a) b _",        // optional item
                    "/ a (a) _",        // variable repetition
                    "/ [C] a _",        // contains a natural class
                    "/ _ p o #",        // one-sided boundary suffix context
                    "/ # p o _",        // one-sided boundary prefix context
                    "/ ந _",            // single literal segment
                    "/ zz _",           // single digraph phoneme in inventory
                })
                    used.PhoneEnvRC.Add(Env(cache, pattern));
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var literal = check.Advisories.Where(item => item.Code == ComposeAdvisoryCodes.LiteralStemEnvironment).ToArray();
        var hitMap = literal.ToDictionary(item => Assert.Single(item.Objects!).Id, item => Assert.Single(item.Objects!).Text);
        Assert.Equal(4, hitMap.Count);
        Assert.Equal("/ ந ட _", hitMap[CanonicalId.FromGuid(tamilPair).Value]);
        Assert.Equal("/ \U00010400 \U00010401 _", hitMap[CanonicalId.FromGuid(nonBmpPair).Value]);
        Assert.Equal("/ a a _", hitMap[CanonicalId.FromGuid(repeated).Value]);
        Assert.Equal("/ ந \u02D0 ட _", hitMap[CanonicalId.FromGuid(withModifier).Value]);
        Assert.Contains(literal, item => item.Message.Contains("'/ ந ட _'", StringComparison.Ordinal));

        var whole = Assert.Single(check.Advisories, item => item.Code == ComposeAdvisoryCodes.WholeWordEnvironment);
        var wholeHit = Assert.Single(whole.Objects!);
        Assert.Equal(CanonicalId.FromGuid(wholeWord).Value, wholeHit.Id);
        Assert.Equal("/ # a _ b #", wholeHit.Text);
    }

    [Fact]
    public void AnInflectionClassWithOneStemIsAnAdvisoryButOneWithTwoIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid lone = default;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var category = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(category);
                IMoInflClass Class(string name)
                {
                    var made = services.GetInstance<IMoInflClassFactory>().Create();
                    category.InflectionClassesOC.Add(made);
                    made.Name.set_String(cache.DefaultAnalWs, name);
                    return made;
                }
                var single = Class("Lone class");
                var pair = Class("Pair class");
                lone = single.Guid;
                void Stem(string form, IMoInflClass inflectionClass)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create(
                        services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
                        SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, cache.DefaultVernWs), "gloss",
                        new SandboxGenericMSA { MsaType = MsaType.kStem, MainPOS = category });
                    entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().InflectionClassRA = inflectionClass;
                }
                Stem("one", single);
                Stem("two", pair);
                Stem("three", pair);
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var advisory = Assert.Single(check.Advisories, item => item.Code == ComposeAdvisoryCodes.OneStemInflectionClass);
        var hit = Assert.Single(advisory.Objects!);
        Assert.Equal(CanonicalId.FromGuid(lone).Value, hit.Id);
        Assert.Equal("Lone class", hit.Text);
    }

    [Fact]
    public void AnEnvironmentNoFormReferencesIsAnOrphanAdvisoryButAReferencedOneIsNot()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid orphan = default;
        Guid referenced = default;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            AddPhonemes(cache, "t", "a");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                referenced = Stem(cache, "ta", "/ t _").PhoneEnvRC.Single().Guid;
                orphan = Env(cache, "/ a _").Guid;
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var orphans = check.Advisories.Where(item => item.Code == GrammarCheckAdvisoryCodes.OrphanEnvironment)
            .SelectMany(item => item.Objects!).ToArray();
        var hit = Assert.Single(orphans, item => item.Id == CanonicalId.FromGuid(orphan).Value);
        Assert.Equal("/ a _", hit.Text);
        Assert.DoesNotContain(orphans, item => item.Id == CanonicalId.FromGuid(referenced).Value);
    }

    [Fact]
    public void ACompoundNonHeadMemberWithAStemNamedFormIsAnAdvisoryNamingTheRuleMemberAndStemName()
    {
        var fwDataPath = BuildCompound(stemNameOnNonHead: true, out var rule, out var stemName);
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        var advisory = Assert.Single(check.Advisories, item => item.Code == ComposeAdvisoryCodes.CompoundNonHeadStemName);
        Assert.Contains("Compound rule 'oblique compound'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("left member 'Nominal'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("stem name 'Oblique'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("whole compound word", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("'algo'", advisory.Message, StringComparison.Ordinal);
        Assert.Equal([CanonicalId.FromGuid(rule).Value, CanonicalId.FromGuid(stemName).Value],
            advisory.Objects!.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void ACompoundWhoseMembersCarryNoStemNameGetsNoStemNameAdvisory()
    {
        var fwDataPath = BuildCompound(stemNameOnNonHead: false, out _, out _);
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        Assert.DoesNotContain(check.Advisories, item => item.Code == ComposeAdvisoryCodes.CompoundNonHeadStemName);
    }

    [Theory]
    [InlineData("no-root", true, "no root entry has category 'Nominal'")]
    [InlineData("derived-only", true, "1 derivational affixes produce category 'Nominal'")]
    [InlineData("restricted-out", true, "1 root entries of category 'Nominal' are excluded by the rule's restrictions: 'algo'")]
    [InlineData("root", false, null)]
    [InlineData("child-root", false, null)]
    [InlineData("restricted-in", false, null)]
    public void ACompoundWhoseNonHeadNoRootCanFillIsAWarningNamingTheRuleSideAndWhatIsDropped(string mode, bool warns, string? expected)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                IPartOfSpeech Category(string label, IPartOfSpeech? parent = null)
                {
                    var made = services.GetInstance<IPartOfSpeechFactory>().Create();
                    if (parent is null) cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(made);
                    else parent.SubPossibilitiesOS.Add(made);
                    made.Name.set_String(cache.DefaultAnalWs, label);
                    return made;
                }
                var nominal = Category("Nominal");
                var proper = Category("Proper", parent: nominal);
                var adjectival = Category("Adjectival");
                var stemType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
                ILexEntry Root(string form, IPartOfSpeech category) => services.GetInstance<ILexEntryFactory>().Create(
                    stemType, SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, cache.DefaultVernWs), "gloss",
                    new SandboxGenericMSA { MsaType = MsaType.kStem, MainPOS = category });
                Root("blanco", adjectival);
                var restriction = services.GetInstance<ICmPossibilityFactory>().Create();
                cache.LangProject.MorphologicalDataOA.ProdRestrictOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
                cache.LangProject.MorphologicalDataOA.ProdRestrictOA.PossibilitiesOS.Add(restriction);
                restriction.Name.set_String(cache.DefaultAnalWs, "compounding");
                switch (mode)
                {
                    case "root": Root("algo", nominal); break;
                    case "child-root": Root("algo", proper); break;
                    case "restricted-in": Root("algo", nominal).MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().Single().ProdRestrictRC.Add(restriction); break;
                    case "restricted-out": Root("algo", nominal); break;
                    case "derived-only":
                        var affix = services.GetInstance<ILexEntryFactory>().Create();
                        var form = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                        affix.LexemeFormOA = form;
                        form.Form.set_String(cache.DefaultVernWs, "ness");
                        var derivational = services.GetInstance<IMoDerivAffMsaFactory>().Create();
                        affix.MorphoSyntaxAnalysesOC.Add(derivational);
                        derivational.FromPartOfSpeechRA = adjectival;
                        derivational.ToPartOfSpeechRA = nominal;
                        break;
                }
                var endo = services.GetInstance<IMoEndoCompoundFactory>().Create();
                cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(endo);
                endo.HeadLast = true;
                endo.Name.set_String(cache.DefaultAnalWs, "noun adjective");
                endo.OverridingMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                endo.OverridingMsaOA.PartOfSpeechRA = adjectival;
                endo.LeftMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                endo.LeftMsaOA.PartOfSpeechRA = nominal;
                if (mode.StartsWith("restricted", StringComparison.Ordinal)) endo.LeftMsaOA.ProdRestrictRC.Add(restriction);
                endo.RightMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                endo.RightMsaOA.PartOfSpeechRA = adjectival;
            });
            loader.SavePrivate(cache);
        }

        Capture(fwDataPath);
        var check = Check(fwDataPath);

        var findings = check.Findings.Where(item => item.Code == GrammarFindingCodes.CompoundNonHeadNoRoot).ToArray();
        if (!warns)
        {
            Assert.Empty(findings);
            Assert.DoesNotContain(check.Summary, item => item.Code == GrammarFindingCodes.CompoundNonHeadNoRoot);
            return;
        }
        var finding = Assert.Single(findings);
        Assert.Equal(GrammarDiagnosticLevel.Warning, finding.Severity);
        Assert.Contains("Compound rule 'noun adjective': its left member", finding.Description, StringComparison.Ordinal);
        Assert.Contains(expected!, finding.Description, StringComparison.Ordinal);
        Assert.Contains("LT-22151", finding.Explanation, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(check.Summary, item => item.Code == GrammarFindingCodes.CompoundNonHeadNoRoot).Count);
    }

    // Left category Nominal, right Adjectival; namedIn places the stem-named entry: left, right, leftChild or none.
    private string BuildCompound(bool stemNameOnNonHead, out Guid rule, out Guid stemName) =>
        BuildCompound(headLast: true, exocentric: false, stemNameOnNonHead ? "left" : "none", out rule, out stemName);

    private string BuildCompound(bool headLast, bool exocentric, string namedIn, out Guid rule, out Guid stemName)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        Guid ruleGuid = default, nameGuid = default;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                IPartOfSpeech Category(string label, IPartOfSpeech? parent = null)
                {
                    var made = services.GetInstance<IPartOfSpeechFactory>().Create();
                    if (parent is null) cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(made);
                    else parent.SubPossibilitiesOS.Add(made);
                    made.Name.set_String(cache.DefaultAnalWs, label);
                    return made;
                }
                var left = Category("Nominal");
                var right = Category("Adjectival");
                var child = Category("Proper", parent: left);
                var holder = namedIn switch { "right" => right, "leftChild" => child, _ => left };
                var name = services.GetInstance<IMoStemNameFactory>().Create();
                holder.StemNamesOC.Add(name);
                name.Name.set_String(cache.DefaultAnalWs, "Oblique");
                nameGuid = name.Guid;
                var entry = services.GetInstance<ILexEntryFactory>().Create(
                    services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
                    SIL.LCModel.Core.Text.TsStringUtils.MakeString("algo", cache.DefaultVernWs), "gloss",
                    new SandboxGenericMSA { MsaType = MsaType.kStem, MainPOS = holder });
                if (namedIn != "none") ((IMoStemAllomorph)entry.LexemeFormOA).StemNameRA = name;
                IMoBinaryCompoundRule compound;
                if (exocentric)
                {
                    var exo = services.GetInstance<IMoExoCompoundFactory>().Create();
                    cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(exo);
                    exo.ToMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                    exo.ToMsaOA.PartOfSpeechRA = left;
                    compound = exo;
                }
                else
                {
                    var endo = services.GetInstance<IMoEndoCompoundFactory>().Create();
                    cache.LangProject.MorphologicalDataOA.CompoundRulesOS.Add(endo);
                    endo.HeadLast = headLast;
                    endo.OverridingMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                    endo.OverridingMsaOA.PartOfSpeechRA = left;
                    compound = endo;
                }
                compound.Name.set_String(cache.DefaultAnalWs, "oblique compound");
                compound.LeftMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                compound.LeftMsaOA.PartOfSpeechRA = left;
                compound.RightMsaOA = services.GetInstance<IMoStemMsaFactory>().Create();
                compound.RightMsaOA.PartOfSpeechRA = right;
                ruleGuid = compound.Guid;
            });
            loader.SavePrivate(cache);
        }
        rule = ruleGuid;
        stemName = nameGuid;
        return fwDataPath;
    }

    [Theory]
    [InlineData(false, false, "right", "right member")]
    [InlineData(false, false, "left", null)]
    [InlineData(true, false, "right", null)]
    [InlineData(false, true, "left", "left member")]
    [InlineData(false, true, "right", "right member")]
    [InlineData(true, false, "leftChild", "left member")]
    public void TheNonHeadMemberFollowsHeadLastAndAnExocentricRuleHasTwoAndASubcategoryEntryCounts(
        bool headLast, bool exocentric, string namedIn, string? expectedMember)
    {
        var fwDataPath = BuildCompound(headLast, exocentric, namedIn, out _, out _);
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        var advisories = check.Advisories.Where(item => item.Code == ComposeAdvisoryCodes.CompoundNonHeadStemName).ToArray();
        if (expectedMember is null) Assert.Empty(advisories);
        else Assert.Contains(advisories, item => item.Message.Contains(expectedMember, StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnconditionedAffixAlternateBlockingAClassRestrictedFormIsFlaggedInGrammarCheck()
    {
        var fwDataPath = BuildSuffixEntry(
            doNotUseForParsing: false,
            out var entryId,
            out var forms,
            ("pa", []),
            ("ra", ["class 1"]));
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        var advisory = Assert.Single(check.Advisories, item => item.Code == GrammarCheckAdvisoryCodes.BlockedAllomorph);
        Assert.Contains("'pa' is listed before 'ra'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("blocks 'ra'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("Black §3.1.4.1", advisory.Message, StringComparison.Ordinal);
        Assert.Equal([entryId, forms["pa"], forms["ra"]], advisory.Objects!.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void NonAdjacentSameClassAffixAllomorphsFailFreeFluctuationAndAreFlaggedInGrammarCheck()
    {
        var fwDataPath = BuildSuffixEntry(
            doNotUseForParsing: false,
            out var entryId,
            out var forms,
            ("pa", ["class 1"]),
            ("ta", ["class 2"]),
            ("ka", ["class 1"]));
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        var advisory = Assert.Single(check.Advisories, item => item.Code == GrammarCheckAdvisoryCodes.BlockedAllomorph);
        Assert.Contains("'pa' is listed before 'ka'", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("not adjacent", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("free-fluctuate", advisory.Message, StringComparison.Ordinal);
        Assert.Contains("Black §3.1.4.1", advisory.Message, StringComparison.Ordinal);
        Assert.Equal([entryId, forms["pa"], forms["ka"]], advisory.Objects!.Select(item => item.Id).ToArray());
    }

    [Fact]
    public void AdjacentIdenticallyConditionedAffixAllomorphsFreeFluctuateAndAreNotFlagged()
    {
        var fwDataPath = BuildSuffixEntry(
            doNotUseForParsing: false,
            out _,
            out _,
            ("pa", ["class 1"]),
            ("ka", ["class 1"]));
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        Assert.DoesNotContain(check.Advisories, item => item.Code == GrammarCheckAdvisoryCodes.BlockedAllomorph);
    }

    [Fact]
    public void ADoNotUseForParsingAffixEntryIsNotFlaggedForBlockedAllomorphs()
    {
        var fwDataPath = BuildSuffixEntry(
            doNotUseForParsing: true,
            out _,
            out _,
            ("pa", []),
            ("ra", ["class 1"]));
        Capture(fwDataPath);

        var check = Check(fwDataPath);

        Assert.DoesNotContain(check.Advisories, item => item.Code == GrammarCheckAdvisoryCodes.BlockedAllomorph);
    }

    private string BuildSuffixEntry(
        bool doNotUseForParsing,
        out string entryId,
        out Dictionary<string, string> formIds,
        params (string Text, string[] ClassNames)[] forms)
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        var createdForms = new Dictionary<string, string>(StringComparer.Ordinal);
        string createdEntryId = string.Empty;
        using (var cache = loader.LoadPrivateCache(fwDataPath))
        {
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var pos = services.GetInstance<IPartOfSpeechFactory>().Create();
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
                pos.Name.set_String(cache.DefaultAnalWs, "Nominal");

                var classes = new Dictionary<string, IMoInflClass>(StringComparer.Ordinal);
                foreach (var className in forms.SelectMany(item => item.ClassNames).Distinct(StringComparer.Ordinal))
                {
                    var inflClass = services.GetInstance<IMoInflClassFactory>().Create();
                    pos.InflectionClassesOC.Add(inflClass);
                    inflClass.Name.set_String(cache.DefaultAnalWs, className);
                    classes[className] = inflClass;
                }

                var suffixType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                entry.DoNotUseForParsing = doNotUseForParsing;
                var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                entry.MorphoSyntaxAnalysesOC.Add(msa);
                msa.PartOfSpeechRA = pos;
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, "PL");
                sense.MorphoSyntaxAnalysisRA = msa;

                for (var i = 0; i < forms.Length; i++)
                {
                    var (text, classNames) = forms[i];
                    var form = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                    if (i == forms.Length - 1) entry.LexemeFormOA = form;
                    else entry.AlternateFormsOS.Add(form);
                    form.MorphTypeRA = suffixType;
                    form.Form.set_String(cache.DefaultVernWs, text);
                    foreach (var className in classNames)
                        form.InflectionClassesRC.Add(classes[className]);
                    createdForms[text] = CanonicalId.FromGuid(form.Guid).Value;
                }
                createdEntryId = CanonicalId.FromGuid(entry.Guid).Value;
            });
            loader.SavePrivate(cache);
        }
        entryId = createdEntryId;
        formIds = createdForms;
        return fwDataPath;
    }

    [Fact]
    public void AGrammarWithNoAdviceKeepsTheCheckOutputAsItWas()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();

        var check = Check(fwDataPath);

        Assert.DoesNotContain(check.Advisories, item => item.Objects is not null);
        Assert.Empty(check.Advisories);
        var advisoryCodes = new[]
        {
            ComposeAdvisoryCodes.WholeWordEnvironment, ComposeAdvisoryCodes.LiteralStemEnvironment,
            ComposeAdvisoryCodes.OneStemInflectionClass, GrammarCheckAdvisoryCodes.OrphanEnvironment,
        };
        Assert.DoesNotContain(check.Findings, finding => advisoryCodes.Contains(finding.Code));
        Assert.DoesNotContain(check.Summary, row => advisoryCodes.Contains(row.Code));
        JsonAssert.LacksKey(JsonSerializer.Serialize(check.Advisories), "objects");
    }

    private static IMoStemAllomorph Stem(LcmCache cache, string form, string environmentText)
    {
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryFactory>().Create(
            services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem),
            SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, cache.DefaultVernWs), "gloss",
            new SandboxGenericMSA { MsaType = MsaType.kStem });
        var environment = services.GetInstance<IPhEnvironmentFactory>().Create();
        cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        environment.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString(environmentText, cache.DefaultVernWs);
        var stem = (IMoStemAllomorph)entry.LexemeFormOA;
        stem.PhoneEnvRC.Add(environment);
        return stem;
    }

    private static System.Collections.Generic.Dictionary<string, IPhPhoneme> AddPhonemes(LcmCache cache, params string[] spellings) =>
        AddPhonemes(cache, false, spellings);

    private static System.Collections.Generic.Dictionary<string, IPhPhoneme> AddPhonemes(
        LcmCache cache, bool intoFirstSet, string[] spellings)
    {
        var made = new System.Collections.Generic.Dictionary<string, IPhPhoneme>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var existing = intoFirstSet ? cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault() : null;
            var set = existing ?? services.GetInstance<IPhPhonemeSetFactory>().Create();
            if (existing is null) cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            foreach (var spelling in spellings)
            {
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                phoneme.Name.set_String(cache.DefaultAnalWs, spelling);
                var code = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(cache.DefaultVernWs, spelling);
                made[spelling] = phoneme;
            }
        });
        return made;
    }

    private static GrammarCheckResponse Check(string fwDataPath) =>
        AssertOutcome(GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(GrammarHealthReports.With(), string.Empty, TimeSpan.Zero),
        }, CancellationToken.None));

    private static GrammarCheckResponse AssertOutcome(CommandOutcome<GrammarCheckResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    [Theory]
    [InlineData("FsClosedValue", false)]
    [InlineData("FsFeatStruc", false)]
    [InlineData("FsClosedValue", true)]
    [InlineData("FsFeatStruc", true)]
    public void NormalizedFeatureSubjectSurvivesReportStorageAndYourWords(string sourceClass, bool conflicting)
    {
        var fwDataPath = _snapshots.RestoreNormalizedFeature();
        var guid = sourceClass == "FsClosedValue" ? _snapshots.SpecGuid : _snapshots.FeatStrucGuid;
        var msaId = _snapshots.MsaId;
        var report = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "TestFixtures", "GrammarHealth", "schema-v6-producer.json")))!;
        var diagnostic = report["diagnostics"]![0]!;
        diagnostic["subjects"] = System.Text.Json.Nodes.JsonNode.Parse($$$"""
            [{"status":"object","guid":"{{{guid}}}","kind":"Unknown",
              "source_class":"{{{(conflicting ? "LexSense" : sourceClass)}}}","field":"Value","title":"Specification",
              "subtitle":null,"internal_id":null,
              "fieldworks":{"status":"unavailable","guid":"{{{guid}}}","reason":"unsupported_kind"}}]
            """);
        report["diagnostics"] = new System.Text.Json.Nodes.JsonArray(diagnostic.DeepClone());
        var result = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(report.ToJsonString(), string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var stored = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        foreach (var findings in new[] { result.Value!.Findings, stored.Value!.Check!.Findings })
        {
            var finding = Assert.Single(findings);
            var subject = Assert.Single(finding.Subject, part => part.SubjectGuid is not null);
            Assert.Equal("Unknown", subject.FieldWorksKind);
            Assert.Equal(conflicting ? "LexSense" : sourceClass, subject.SourceClass);
            var reach = subject.Reach!;
            var word = new AssessmentWordResult("synthetic", "no-analysis", false, "Search completed", 1)
            {
                StoredAnalyses = [new ParserReading([new ParserReadingMorph("synthetic", "", "", null, false, null)
                    { GrammaticalInfoId = msaId }]) { StoredAnalysisOpinion = ReadingGrade.Approved }],
            };
            var attributed = WarningWordsQuery.YourWordsOf(finding, [word])!;
            if (conflicting)
            {
                Assert.Equal(WarningAttributionReason.WrongClass, reach.Reason);
                Assert.Empty(attributed.Words);
            }
            else
            {
                Assert.Equal(WarningWordsPath.ThroughFeatureOwners, reach.Path);
                Assert.Equal([msaId], reach.GrammaticalInfoIds);
                Assert.Equal(WarningAttributionState.ExactUses, attributed.State);
                Assert.Equal("synthetic", Assert.Single(attributed.Words).Row.Word);
            }
        }
    }

    [Fact]
    public void CapturedSubjectStatusPreventsLiveReachEvenWhenTheGuidNowExists()
    {
        var subject = new GrammarWarningPart("Missing entry", GrammarWarningPartRole.Missing,
            _pristine.Seed.FirstEntryId.ToString("D"), "LexEntry")
        {
            SubjectGuid = _pristine.Seed.FirstEntryId.ToString("D"), Status = GrammarSubjectStatus.UnresolvedReference,
        };
        var unresolved = SIL.Motif.Projection.Grammar.WarningReachReader.Reach(subject,
            () => throw new InvalidOperationException("Captured unresolved references never resolve against a later project."));
        Assert.Equal(WarningWordsPath.MissingObject, unresolved!.Path);
        Assert.Equal("UnresolvedReference", unresolved.Reason.ToString());
        var settings = SIL.Motif.Projection.Grammar.WarningReachReader.Reach(subject with
        {
            Status = GrammarSubjectStatus.ProjectSettings,
        }, () => throw new InvalidOperationException("Settings never resolve as objects."));
        Assert.Equal(WarningWordsPath.ProjectWide, settings!.Path);
    }

    [Theory]
    [InlineData("locale")]
    [InlineData("explanation")]
    [InlineData("status")]
    [InlineData("live-link")]
    public void SchemaFourMissingFieldsAndFalseLiveLinksAreRefused(string defect)
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var raw = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "TestFixtures", "GrammarHealth", "schema-v6-producer.json")))!.AsObject();
        var finding = raw["diagnostics"]![1]!;
        var subject = finding["subjects"]![1]!;
        if (defect == "locale") raw.Remove("locale");
        else if (defect == "explanation") finding.AsObject().Remove("explanation");
        else if (defect == "status") subject.AsObject().Remove("status");
        else subject["fieldworks"] = raw["diagnostics"]![0]!["subjects"]![0]!["fieldworks"]!.DeepClone();
        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(raw.ToJsonString(), string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);
        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.malformed-findings", outcome.Refusal!.Code);
    }

    [Fact]
    public void ProducerSchemaFourRetainsAdviceAndUnresolvedSubjects()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestFixtures", "GrammarHealth", "schema-v6-producer.json"));
        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(raw, string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        using var projected = JsonDocument.Parse(JsonSerializer.Serialize(outcome.Value));
        Assert.Equal("en", projected.RootElement.GetProperty("Locale").GetString());
        var finding = projected.RootElement.GetProperty("Findings")[1];
        Assert.Equal("An affix template refers to a slot that cannot be resolved.", finding.GetProperty("Explanation").GetString());
        Assert.Equal("posEdit", finding.GetProperty("FieldWorksPlaces")[0].GetProperty("Tool").GetString());
        var subject = finding.GetProperty("Subject")[1];
        Assert.Equal("unresolved_reference", subject.GetProperty("Status").GetString());
        Assert.Equal("SuffixSlots", subject.GetProperty("Field").GetString());
        Assert.Null(subject.GetProperty("FieldWorksLink").GetString());
        Assert.Equal("unresolved_reference", subject.GetProperty("LinkReason").GetString());
        var stored = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        Assert.Contains("An affix template refers", JsonSerializer.Serialize(stored.Value), StringComparison.Ordinal);
    }

    [Fact]
    public void CapturedPinnedParserAdviceSurvivesReadingAndStorageForEveryKind()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var raw = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestFixtures", "GrammarHealth",
            "schema-v6-seeded.json"));
        using var document = JsonDocument.Parse(raw);
        var diagnostics = document.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.True(diagnostics.Select(item => item.GetProperty("code").GetString()).Distinct().Count() >= 3);
        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(raw, string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var stored = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        foreach (var findings in new[] { outcome.Value!.Findings, stored.Value!.Check!.Findings })
        {
            Assert.Equal(diagnostics.Length, findings.Count);
            foreach (var (diagnostic, finding) in diagnostics.Zip(findings))
            {
                Assert.Equal(diagnostic.GetProperty("code").GetString(), finding.Code);
                Assert.Equal(diagnostic.GetProperty("explanation").GetString(), finding.Explanation);
                Assert.Equal(diagnostic.GetProperty("guidance").GetString(), finding.Guidance);
                Assert.Equal(diagnostic.GetProperty("description").GetString(), finding.Description);
                Assert.False(string.IsNullOrWhiteSpace(finding.Explanation));
                Assert.False(string.IsNullOrWhiteSpace(finding.Guidance));
            }
        }
    }

    [Fact]
    public void NoBaselineRefuses_AndNeverReachesTheParser()
    {
        var fwDataPath = _pristine.CopyProjectFile();
        var invoker = new FakeInvoker
        {
            Respond = _ => throw new InvalidOperationException("Must not reach the parser without a Baseline."),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("baseline.missing", outcome.Refusal!.Code);
        Assert.Contains("motif baseline capture --project <fwdata>", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Empty(invoker.Requests);
    }

    [Fact]
    public void CancelledGrammarCheckIsATypedCancellationRefusal()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var outcome = GrammarCheckQuery.Query(
            new GrammarCheckRequest(fwDataPath), new FakeInvoker(), cancellation.Token);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.cancelled", outcome.Refusal!.Code);
    }

    [Fact]
    public void ABaselineReadsReportDiagnosticsAndIgnoresStderr()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var entryGuid = _pristine.Seed.FirstEntryId.ToString("D");
        var openGuid = _pristine.Seed.SecondEntryId.ToString("D");
        var report = Report(entryGuid, openGuid);
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(
                report,
                "warning: stderr-only warning\n", TimeSpan.Zero),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var response = outcome.Value!;
        Assert.True(response.HasBaseline);
        Assert.Equal(2, response.Findings.Count);
        Assert.Equal(2, response.Summary.Count);
        Assert.DoesNotContain(response.Findings, finding => finding.Text.Contains("stderr-only", StringComparison.Ordinal));
        using (var checkJson = JsonDocument.Parse(JsonSerializer.Serialize(response)))
        {
            Assert.Equal(2, checkJson.RootElement.GetProperty("CheckedLexemeCount").GetInt32());
            Assert.Equal(0, checkJson.RootElement.GetProperty("CheckedRuleCount").GetInt32());
            Assert.Empty(checkJson.RootElement.GetProperty("Advisories").EnumerateArray());
        }

        var warning = response.Findings[0];
        Assert.Equal(GrammarDiagnosticLevel.Warning, warning.Severity);
        Assert.Equal(GrammarFindingOrigin.Import, warning.Origin);
        Assert.Equal("Partial morpheme analysis", warning.Group);
        Assert.Equal("Lexical entry 'mbo' has no grammatical category.", warning.Description);
        Assert.Equal("In Lexicon > Lexicon Edit, set Grammatical Info. > Category.", warning.Guidance);
        Assert.Equal(2, warning.Subject.Count);

        var entry = warning.Subject[0];
        Assert.Equal("mbo (ADD)", entry.Text);
        Assert.Equal("mbo", entry.Title);
        Assert.Equal("ADD", entry.Subtitle);
        Assert.Equal("LexEntry", entry.FieldWorksKind);
        Assert.Equal(entryGuid, entry.ObjectId);
        Assert.Equal(entryGuid, entry.SubjectGuid);
        Assert.Null(entry.InternalId);
        Assert.Equal(FieldWorksLinkStatus.Available, entry.LinkStatus);
        Assert.Equal("lexiconEdit", entry.FieldWorksTool);
        Assert.Equal(openGuid, entry.FieldWorksGuid);
        Assert.Contains(openGuid, entry.FieldWorksLink, StringComparison.Ordinal);

        var phoneme = warning.Subject[1];
        Assert.Equal("ng", phoneme.Text);
        Assert.Equal("PhPhoneme", phoneme.FieldWorksKind);
        Assert.Equal(FieldWorksLinkReason.UnsupportedKind, phoneme.LinkReason);
        Assert.Null(phoneme.FieldWorksLink);

        var info = response.Findings[1];
        Assert.Equal(GrammarDiagnosticLevel.Information, info.Severity);
        Assert.Equal(GrammarFindingOrigin.Check, info.Origin);
        Assert.Equal("Duplicate segment features", info.Group);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response));
        Assert.False(json.RootElement.TryGetProperty("FieldWorksProject", out _));
        var reportFinding = json.RootElement.GetProperty("Findings")[0];
        Assert.Equal("warning", reportFinding.GetProperty("Severity").GetString());
        Assert.Equal("import", reportFinding.GetProperty("Origin").GetString());
        Assert.False(reportFinding.TryGetProperty("Audience", out _));
        Assert.Equal(entryGuid, reportFinding.GetProperty("Subject")[0].GetProperty("SubjectGuid").GetString());
        Assert.Null(reportFinding.GetProperty("Subject")[0].GetProperty("InternalId").GetString());
        Assert.False(reportFinding.GetProperty("Subject")[0].TryGetProperty("OpenTargetTool", out _));
        Assert.Equal("available", reportFinding.GetProperty("Subject")[0].GetProperty("LinkStatus").GetString());
        Assert.Equal("object", reportFinding.GetProperty("Subject")[0].GetProperty("Role").GetString());
        Assert.Equal("unsupported_kind", reportFinding.GetProperty("Subject")[1].GetProperty("LinkReason").GetString());
        Assert.Equal("info", json.RootElement.GetProperty("Summary")[1].GetProperty("Level").GetString());

        var request = Assert.IsType<PanGlossRequest.GrammarHealth>(Assert.Single(invoker.Requests).Request);
        Assert.EndsWith(".fwdata", request.GrammarPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFileNameWithoutExtension(fwDataPath), request.FieldWorksProjectName);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("placeholder")]
    [InlineData("incorrect")]
    public void CheckedInventoryComesFromTheSelectedBaselineWhenItsSavedSummaryIsUnavailableOrWrong(
        string summaryState)
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var summary = ReadCurrentSummary(fwDataPath);
        AddLexicalEntryToLiveProject(fwDataPath);
        switch (summaryState)
        {
            case "absent":
                ReplaceSummary(fwDataPath, null);
                break;
            case "placeholder":
                ReplaceSummary(fwDataPath, JsonSerializer.Serialize(ProjectSummarySnapshot.Empty,
                    MotifJson.CreateOptions()));
                break;
            case "incorrect":
                Assert.NotEmpty(summary.WritingSystems);
                ReplaceSummary(fwDataPath, JsonSerializer.Serialize(summary with
                {
                    LexemeCount = 0,
                    WordformCount = 17,
                }, MotifJson.CreateOptions()));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(summaryState));
        }

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(GrammarHealthReports.With(), string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(2, outcome.Value!.CheckedLexemeCount);
        Assert.Equal(0, outcome.Value.CheckedRuleCount);
        Assert.Empty(outcome.Value.Advisories);
    }

    [Fact]
    public void AVersionFourReportRetainsErrorsAsDistinctFindings()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var fixturePath = Path.Combine(RepoPaths.FindRepoRoot(), "tests", "SIL.Motif.Tests.Support",
            "TestFixtures", "GrammarHealth", "schema-v6-error.json");
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(File.ReadAllText(fixturePath), string.Empty, TimeSpan.Zero),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var error = Assert.Single(outcome.Value!.Findings);
        Assert.Equal("error", error.Severity.ToWireValue());
        Assert.Equal("error: hc-invalid-feature-system: A feature system could not be loaded.", error.Text);
        Assert.Equal("error", outcome.Value.Summary.Single().Level.ToWireValue());
    }

    [Fact]
    public void ErrorFindingsInTheReportSurviveTheParserNonzeroExit()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var report = JsonSerializer.Serialize(new
        {
            schema = "pangloss.grammar-health", schemaVersion = 6, fst_checked = false, fst_check_error = (string?)null, locale = "en",
            fieldworks_project = new { name = "Synthetic", source = "argument" },
            summary = new[]
            {
                new { code = "grammar.msa.no-allomorphs", group_name = "No usable entry allomorphs", blocks_fst = false, fst_reason = (string?)null, level = "error", count = 1 },
            },
            diagnostics = new[]
            {
                new
                {
                    blocks_fst = false, fst_reason = (string?)null, level = "error", code = "grammar.msa.no-allomorphs",
                    group_name = "No usable entry allomorphs", origin = "import",
                    description = "Lexical entry 'kat' has no usable allomorphs.",
                    guidance = "Add or correct an allomorph for the named lexical entry.",
                    title = "No usable entry allomorphs", explanation = "Lexical entry 'kat' has no usable allomorphs.", help_path = (string?)null, help_body = (string?)null,
                    fieldworks_places = Array.Empty<object>(), scope = "project_settings",
                    subjects = Array.Empty<object>(),
                },
            },
        });
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Refused(1, "grammar has errors", report,
                "pangloss grammar-health exited 1: grammar has errors"),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var finding = Assert.Single(outcome.Value!.Findings);
        Assert.Equal("Error", finding.Severity.ToString());
        Assert.Equal("error", finding.Severity.ToWireValue());
        Assert.Equal("grammar.msa.no-allomorphs", finding.Code);
        Assert.Equal(1, Assert.Single(outcome.Value.Summary).Count);
    }

    [Fact]
    public void AParserNonzeroExitWithoutErrorFindingsRemainsARefusal()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Refused(1, "unexpected failure",
                Report(_pristine.Seed.FirstEntryId.ToString("D"), "5c9e433d-cc9b-4d12-b8cb-b5840f46dbd2"),
                "pangloss grammar-health exited 1: unexpected failure"),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.parser-refused", outcome.Refusal!.Code);
    }

    [Fact]
    public void AMalformedReportRetainsTheParserContractAndReadFailureForDiagnosis()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var report = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "TestFixtures", "GrammarHealth", "schema-v6-navigation.json")))!.AsObject();
        report.Remove("locale");
        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(report.ToJsonString(), string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.malformed-findings", outcome.Refusal!.Code);
        Assert.Equal(PanGlossInterfaceVersions.SourceTag, outcome.Refusal.Facts["parserSourceTag"]);
        Assert.Equal("6", outcome.Refusal.Facts["expectedSchemaVersion"]);
        Assert.Contains("locale", outcome.Refusal.Facts["parseError"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(outcome.Refusal.Facts["parseError"], outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AReportWithTheOldFindingsMemberIsRejected()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(
                "{\"schema\":\"pangloss.grammar-health\",\"schemaVersion\":6,\"summary\":[],\"findings\":[]}",
                string.Empty, TimeSpan.Zero),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.malformed-findings", outcome.Refusal!.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void AnUnsupportedSchemaVersionNamesTheVersionAndUpdateRequirement(int schemaVersion)
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(
                $"{{\"schema\":\"pangloss.grammar-health\",\"schemaVersion\":{schemaVersion}}}", string.Empty, TimeSpan.Zero),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.unsupported-schema", outcome.Refusal!.Code);
        Assert.Contains($"version {schemaVersion}", outcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("version 6", outcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update PanGloss and Motif", outcome.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"schema\":\"pangloss.grammar-health\",\"schemaVersion\":6,\"fieldworks_project\":{\"name\":null,\"source\":null},\"summary\":[],\"findings\":[]}")]
    public void AReportWithoutTheReportObjectAndDiagnosticsEnvelopeIsMalformed(string report)
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(report, string.Empty, TimeSpan.Zero),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.malformed-findings", outcome.Refusal!.Code);
    }

    [Fact]
    public void EveryRequestedReloadChecksTheParserAgain()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(
                GrammarHealthReports.With(("hc-undeclared-segment", [])),
                string.Empty, TimeSpan.Zero),
        };
        var request = new GrammarCheckRequest(fwDataPath);

        var first = GrammarCheckQuery.Query(request, invoker, CancellationToken.None, parserStamp: "build-1");
        var second = GrammarCheckQuery.Query(request, invoker, CancellationToken.None, parserStamp: "build-1");
        var otherParser = GrammarCheckQuery.Query(request, invoker, CancellationToken.None, parserStamp: "build-2");

        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Equal(first.Value!.Findings.Single().Text, second.Value!.Findings.Single().Text);
        Assert.True(otherParser.Succeeded, otherParser.Refusal?.Message);
        Assert.Equal(3, invoker.Requests.Count);
    }

    [Fact]
    public void AParserThatDeclinesIsATypedRefusal_NotAnException()
    {
        var fwDataPath = _snapshots.RestoreCapturedPristine();
        var invoker = new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Unavailable("Could not find the pangloss executable."),
        };

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(fwDataPath), invoker, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal("grammarcheck.parser-unavailable", outcome.Refusal!.Code);
    }

    private static string Report(string entryGuid, string openGuid) => JsonSerializer.Serialize(new
    {
        schema = "pangloss.grammar-health", schemaVersion = 6, fst_checked = false, fst_check_error = (string?)null, locale = "en",
        fieldworks_project = new { name = "Synthetic", source = "argument" },
        summary = new[]
        {
            new { code = "hc-partial-morpheme", group_name = "Partial morpheme analysis", blocks_fst = false, fst_reason = (string?)null, level = "warning", count = 1 },
            new { code = "hc-duplicate-feature-bundle", group_name = "Duplicate segment features", blocks_fst = false, fst_reason = (string?)null, level = "info", count = 1 },
        },
        diagnostics = new object[]
        {
            new
            {
                blocks_fst = false, fst_reason = (string?)null, level = "warning",
                code = "hc-partial-morpheme",
                group_name = "Partial morpheme analysis",
                origin = "import",
                description = "Lexical entry 'mbo' has no grammatical category.",
                guidance = "In Lexicon > Lexicon Edit, set Grammatical Info. > Category.",
                    title = "Partial morpheme analysis", explanation = "Lexical entry 'mbo' has no grammatical category.", help_path = (string?)null, help_body = (string?)null,
                    fieldworks_places = Array.Empty<object>(), scope = "object",
                subjects = new object[]
                {
                    new
                    {
                        kind = "LexEntry", status = "object", field = (string?)null, source_class = (string?)null, title = "mbo", subtitle = "ADD", guid = entryGuid,
                        internal_id = (string?)null,
                        opens_in = new { tool = "lexiconEdit", guid = openGuid },
                        fieldworks = new
                        {
                            status = "available", guid = openGuid, tool = "lexiconEdit",
                            url = $"silfw://localhost/link?database=Sena%203&tool=lexiconEdit&guid={openGuid}&tag=",
                        },
                    },
                    new
                    {
                        kind = "PhPhoneme", status = "object", field = (string?)null, source_class = (string?)null, title = "ng", subtitle = (string?)null, guid = (string?)null,
                        internal_id = (string?)null,
                        fieldworks = new { status = "unavailable", reason = "unsupported_kind", guid = (string?)null },
                    },
                },
            },
            new
            {
                blocks_fst = false, fst_reason = (string?)null, level = "info", code = "hc-duplicate-feature-bundle", group_name = "Duplicate segment features",
                origin = "check", description = "Two phonemes share the same feature values.", guidance = (string?)null,
                    title = "Duplicate segment features", explanation = "Two phonemes share the same feature values.", help_path = (string?)null, help_body = (string?)null,
                    fieldworks_places = Array.Empty<object>(), scope = "project_settings",
                subjects = Array.Empty<object>(),
            },
        },
    });

    [Fact]
    public void EachSubjectReachesWhatItLeadsToInTheCheckedProject_AndTheStoredCheckKeepsIt()
    {
        var grammar = WarningGrammar.Author(_pristine);
        var seed = _pristine.Seed;
        Capture(grammar.FwDataPath);
        var report = GrammarHealthReports.With(
            ("allomorph", [new("MoForm", "motifa", seed.FirstLexemeFormId)]),
            ("grammatical-info", [new("MoStemMsa", "motifa", grammar.FirstMsa)]),
            ("entry", [new("LexEntry", "motifa", seed.FirstEntryId)]),
            ("sense", [new("LexSense", "first seeded gloss", seed.FirstSenseId)]),
            ("environment", [new("PhEnvironment", "/ _ [V]", grammar.VowelsBefore)]),
            ("natural-class", [new("PhNaturalClass", "V", grammar.Vowels)]),
            ("rule", [new("PhRegularRule", "Vowel harmony", grammar.Harmony)]),
            ("phoneme", [new("PhPhoneme", "u", grammar.U)]),
            ("letter", [new("PhPhoneme", "ng")]),
            ("template", [new("MoInflAffixTemplate", "Verb template", Guid.NewGuid())]),
            ("gone", [new("LexEntry", "kata", Guid.NewGuid())]),
            ("nothing", []));

        var outcome = GrammarCheckQuery.Query(new GrammarCheckRequest(grammar.FwDataPath), new FakeInvoker
        {
            Respond = _ => new PanGlossOutcome.Completed(report, string.Empty, TimeSpan.Zero),
        }, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var reach = outcome.Value!.Findings.ToDictionary(finding => finding.Code!,
            finding => finding.Subject.SingleOrDefault()?.Reach);
        string Id(Guid guid) => guid.ToString("D");
        Assert.Equal((WarningWordsPath.Uses, Id(seed.FirstLexemeFormId)),
            (reach["allomorph"]!.Path, Assert.Single(reach["allomorph"]!.AllomorphIds)));
        Assert.Equal((WarningWordsPath.Uses, Id(grammar.FirstMsa)),
            (reach["grammatical-info"]!.Path, Assert.Single(reach["grammatical-info"]!.GrammaticalInfoIds)));
        Assert.Equal((WarningWordsPath.ThroughAllomorphs, Id(seed.FirstLexemeFormId)),
            (reach["entry"]!.Path, Assert.Single(reach["entry"]!.AllomorphIds)));
        Assert.Equal((WarningWordsPath.ThroughGrammaticalInfo, Id(grammar.FirstMsa)),
            (reach["sense"]!.Path, Assert.Single(reach["sense"]!.GrammaticalInfoIds)));
        Assert.Equal((WarningWordsPath.ThroughAllomorphs, Id(seed.SecondLexemeFormId)),
            (reach["environment"]!.Path, Assert.Single(reach["environment"]!.AllomorphIds)));
        Assert.Equal(WarningWordsPath.ThroughEnvironmentsAndRules, reach["natural-class"]!.Path);
        Assert.Empty(reach["natural-class"]!.AllomorphIds);
        Assert.Equal([WarningAttributionReason.UnresolvedEnvironmentNotation], reach["natural-class"]!.AttributionLimits);
        Assert.Equal((WarningWordsPath.ProjectWide, WarningAttributionReason.NoWordAttribution),
            (reach["rule"]!.Path, reach["rule"]!.Reason));
        Assert.Equal((WarningWordsPath.Spelling, "u"), (reach["phoneme"]!.Path, Assert.Single(reach["phoneme"]!.Spellings)));
        Assert.Equal((WarningWordsPath.Spelling, "ng"), (reach["letter"]!.Path, Assert.Single(reach["letter"]!.Spellings)));
        Assert.Equal((WarningWordsPath.MissingObject, WarningAttributionReason.StaleGuid),
            (reach["template"]!.Path, reach["template"]!.Reason));
        Assert.Equal(WarningAttributionReason.StaleGuid, reach["gone"]!.Reason);
        Assert.Null(reach["nothing"]);
        Assert.All(outcome.Value.Findings, finding => Assert.Null(finding.YourWords));

        var stored = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(grammar.FwDataPath)).Value!.Check!;
        Assert.Equal(JsonSerializer.Serialize(outcome.Value.Findings.Select(finding => finding.Subject)),
            JsonSerializer.Serialize(stored.Findings.Select(finding => finding.Subject)));
    }

    [Theory]
    [InlineData("ahead", true)]
    [InlineData("reverse", false)]
    [InlineData("separate", false)]
    [InlineData("ignored", false)]
    [InlineData("not-reduplicating", false)]
    public void ARestrictedSolidCopyAheadOfAWholeStemHyphenCopyWarnsWithoutRefusingTheGrammar(string arrangement, bool warns)
    {
        var path = _pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        CanonicalId entryId, solidId, hyphenId;
        using (var cache = loader.LoadPrivateCache(path))
        {
            var phones = AddPhonemes(cache, "p", "u", "l", "-");
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var (text, phone) in phones)
                {
                    cache.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC.Add(phone);
                    phone.CodesOS[0].Representation.set_String(cache.DefaultVernWs, text);
                }
            });
            CanonicalId Phone(string text) => CanonicalId.FromGuid(phones[text].Guid);
            var category = CanonicalId.FromGuid(_pristine.Seed.PartOfSpeechId);
            var msa = new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, category, category);
            var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            AffixProcessInputPart[] shape = [new("p", Phoneme: Phone("p")), new("u", Phoneme: Phone("u")), new("l", Phoneme: Phone("l"))];
            AffixProcessOutputStep[] solid = [new(Copy: "p"), new(Copy: "u"), new(Copy: "l"), new(Copy: "p"), new(Copy: "u"), new(Copy: "l")];
            if (arrangement == "not-reduplicating") solid = [new(Copy: "p"), new(Copy: "u")];
            AffixProcessInputPart[] whole = [new("rest", Remaining: true)];
            AffixProcessOutputStep[] hyphen = [new(Copy: "rest"), new(Insert: [Phone("-")]), new(Copy: "rest")];
            var first = Apply(AuthorAffixProcessComposer.Build(cache, new(
                CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix), "REDUP", ws, msa,
                arrangement == "reverse" ? shape : whole, arrangement == "reverse" ? solid : hyphen,
                Form: "REDUP", FormWritingSystem: vern)));
            entryId = first.Single(operation => operation.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value;
            var firstForm = first.Single(operation => operation.Kind == LexEntryLexemeFormOperationKinds.CreateLexemeForm).EntityId!.Value;
            var second = arrangement == "separate"
                ? Apply(AuthorAffixProcessComposer.Build(cache, new(CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix),
                    "REDUP-solid", ws, msa, shape, solid)))
                : Apply(AuthorAffixProcessAllomorphComposer.Build(cache,
                    new(entryId, arrangement == "reverse" ? whole : shape, arrangement == "reverse" ? hyphen : solid)));
            var secondForm = second.Single(operation => operation.Kind is LexEntryLexemeFormOperationKinds.CreateLexemeForm or
                LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms).EntityId!.Value;
            solidId = arrangement == "reverse" ? firstForm : secondForm;
            hyphenId = arrangement == "reverse" ? secondForm : firstForm;
            if (arrangement == "ignored")
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId.ToGuid()).DoNotUseForParsing = true);
            loader.SavePrivate(cache);

            OperationEnvelope[] Apply(System.Collections.Generic.IReadOnlyList<OperationEnvelope> operations)
            {
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    foreach (var operation in operations)
                        OperationHandlerRegistry.Resolve(operation.Kind, "reduplication warning fixture").ApplyAndCaptureEffect(cache, operation, []);
                });
                return operations.ToArray();
            }
        }
        var bytes = File.ReadAllBytes(path);
        Capture(path);
        var check = Check(path);
        const string code = "grammar.restricted-solid-blocks-hyphen";
        var findings = check.Findings.Where(finding => finding.Code == code).ToArray();
        if (warns)
        {
            var finding = Assert.Single(findings);
            Assert.Equal(GrammarDiagnosticLevel.Warning, finding.Severity);
            Assert.Contains("REDUP", finding.Description, StringComparison.Ordinal);
            Assert.Contains("solid copy (pul copied twice)", finding.Description, StringComparison.Ordinal);
            Assert.Contains("REDUP (whole stem + '-' + whole stem)", finding.Description, StringComparison.Ordinal);
            Assert.Contains("own entry", finding.Guidance, StringComparison.Ordinal);
            Assert.Equal(new[] { entryId.Value, solidId.Value, hyphenId.Value }.Order(),
                finding.Subject.Select(subject => subject.ObjectId).Order());
            Assert.Equal(1, Assert.Single(check.Summary, summary => summary.Code == code).Count);
            var stored = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(path)).Value!.Check!;
            Assert.Contains(stored.Findings, finding => finding.Code == code);
        }
        else Assert.Empty(findings);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    private void Capture(string fwDataPath)
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), NewManagedRoot());
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    private static ProjectSummarySnapshot ReadCurrentSummary(string fwDataPath)
    {
        var result = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var evidence = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            return CommandOutcome<ProjectSummarySnapshot>.Success(evidence!.Summary);
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
        return result.Value!;
    }

    private static void ReplaceSummary(string fwDataPath, string? summaryJson)
    {
        var result = ProjectStoreCommand.Run(fwDataPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = summaryJson is null
                ? "DELETE FROM BaselineSummaries;"
                : "UPDATE BaselineSummaries SET SummaryJson = $summary;";
            if (summaryJson is not null) command.Parameters.AddWithValue("$summary", summaryJson);
            command.ExecuteNonQuery();
            return CommandOutcome<object>.Success(new object());
        });
        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    private static void AddLexicalEntryToLiveProject(string fwDataPath)
    {
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadPrivateCache(fwDataPath);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
        loader.SavePrivate(cache);
    }

    private string NewManagedRoot()
    {
        var root = Path.Combine(_managedRootsParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
