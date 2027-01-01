using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Projection.Retirement;
using SIL.Motif.Runner.Retirement;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Retirement;

[Collection(LcmCacheTestCollection.Name)]
public sealed class AllomorphReferenceFootprintTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly IMoAffixAllomorph _retired;
    private readonly Guid _wordform;

    public AllomorphReferenceFootprintTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        (_retired, _wordform) = SeedReferences(_cache, pristine.Seed);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void CensusIncludesEveryModelAndCustomReferenceAndAllAffectedReadings()
    {
        var before = ProjectObjectDigest(_cache);
        var judgmentSnapshot = SIL.Motif.Projection.HumanJudgments.HumanJudgmentReader.Read(_cache);
        Assert.True(judgmentSnapshot.Judgments.Count == 2,
            $"Capability={judgmentSnapshot.Capability}; message={judgmentSnapshot.Message}; " +
            $"records={_cache.LangProject.ResearchNotebookOA.RecordsOC.Count}; " +
            $"unavailable={string.Join(" | ", judgmentSnapshot.Unavailable.Select(item => item.Message))}");

        var footprint = AllomorphReferenceFootprintReader.Read(_cache, [_retired.Guid]);
        var again = AllomorphReferenceFootprintReader.Read(_cache, [_retired.Guid]);

        Assert.Equal(footprint.Digest, again.Digest);
        Assert.Equal(before, ProjectObjectDigest(_cache));
        Assert.True(Assert.IsAssignableFrom<IList<AllomorphReference>>(footprint.References).IsReadOnly);
        Assert.IsType<System.Collections.ObjectModel.ReadOnlyDictionary<string, int>>(footprint.Counts.ByReferenceKind);
        Assert.StartsWith("sha256:", footprint.MasterModelSha256);
        Assert.StartsWith("sha256:", footprint.CacheMetadataSha256);
        Assert.Contains(footprint.ReferenceFields, field => field.DeclaringClass == "WfiMorphBundle" && field.Name == "Morph");
        Assert.Contains(footprint.ReferenceFields, field => field.DeclaringClass == "MoAlloAdhocProhib" && field.Name == "FirstAllomorph");
        Assert.Contains(footprint.ReferenceFields, field => field.DeclaringClass == "MoAlloAdhocProhib" && field.Name == "RestOfAllos");
        Assert.Contains(footprint.ReferenceFields, field => field.DeclaringClass == "MoAlloAdhocProhib" && field.Name == "Allomorphs");
        Assert.Contains(footprint.ReferenceFields, field => field.DeclaringClass == "LexDb" && field.Name == "AllomorphIndex");
        Assert.Contains(footprint.ReferenceFields, field => field.DeclaringClass == "LexEntry" && field.Name == "MotifRetirementReference" && field.IsCustom);
        var bundleReferences = footprint.References.Where(item => item.Kind == "bundle-morph").ToArray();
        Assert.Equal(5, bundleReferences.Length);
        Assert.Equal(3, footprint.Counts.ApprovedBundles);
        Assert.Equal(1, footprint.Counts.DisapprovedBundles);
        Assert.Equal(1, footprint.Counts.UnknownBundles);
        Assert.Equal(2, footprint.Counts.ApprovedAnalyses);
        Assert.Equal(1, footprint.Counts.DisapprovedAnalyses);
        Assert.Equal(1, footprint.Counts.UnknownAnalyses);
        Assert.Equal(5, footprint.Counts.Bundles);

        var affected = Assert.Single(footprint.AffectedWordforms);
        Assert.Equal(_wordform, affected.Wordform);
        Assert.Equal(5, affected.Analyses.Count);
        Assert.Equal(3, affected.Analyses.Count(item => item.Opinion == "approved"));
        Assert.Contains(affected.Analyses, item => item.Morphs.All(morph => morph.Form != _retired.Guid));

        var adHoc = footprint.References.Where(item => item.Kind.StartsWith("adhoc-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(5, adHoc.Length);
        Assert.Equal(2, adHoc.Select(item => item.Rule).Distinct().Count());
        Assert.Equal(1, adHoc.Count(item => item.Grouped == true));
        Assert.Equal(4, adHoc.Count(item => item.Enabled == false));
        Assert.Equal(2, adHoc.Count(item => item.Ordinal is null));
        Assert.Equal(3, adHoc.Count(item => item.Ordinal is not null));

        Assert.Contains(footprint.References, item => item.IsCustom && item.SourceClass == "LexEntry" &&
            item.Field == "MotifRetirementReference" && item.TargetForm == _retired.Guid);
        Assert.Contains(footprint.References, item => item.SourceClass == "LexDb" && item.Field == "AllomorphIndex");
        var historical = Assert.Single(footprint.HistoricalReferences,
            item => item.JudgmentKind == nameof(SIL.Motif.Contract.HumanJudgments.DispositionJudgment));
        Assert.Equal("MoAffixAllomorph", historical.Class);
        Assert.Equal(CanonicalId.FromGuid(_retired.Guid).Value, historical.Id);
        var negativeReference = Assert.Single(footprint.HistoricalReferences,
            item => item.JudgmentKind == nameof(SIL.Motif.Contract.HumanJudgments.ReviewedNegativeJudgment));
        Assert.Equal("MoForm", negativeReference.Class);
        Assert.Equal("negative-morph-form:0", negativeReference.Role);
        Assert.DoesNotContain(footprint.References,
            item => item.SourceObject == CanonicalId.Parse(historical.RecordId).ToGuid());
        Assert.Contains(footprint.OwnedDependents, item => item.TargetForm == _retired.Guid &&
            item.DeclaringClass == "MoAffixAllomorph" && item.Field == "MsEnvFeatures");
        Assert.Empty(footprint.Unavailable);
    }

    [Fact]
    public void SeededStemMsaVirtualBackReferenceDoesNotBlockTheCensus()
    {
        var metadata = (IFwMetaDataCacheManaged)_cache.MetaDataCacheAccessor;
        var kernelMetadata = (IFwMetaDataCache)metadata;
        var owningEntryFields = metadata.GetFieldIds().Where(field =>
            metadata.GetOwnClsName(field) == "MoMorphSynAnalysis" &&
            metadata.GetFieldName(field) == "OwningEntry").ToArray();
        Assert.NotEmpty(owningEntryFields);
        Assert.All(owningEntryFields, field => Assert.True(kernelMetadata.get_IsVirtual(field)));

        var seededStemMsa = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .SelectMany(entry => entry.MorphoSyntaxAnalysesOC)
            .OfType<IMoStemMsa>()
            .FirstOrDefault();
        Assert.NotNull(seededStemMsa);

        var footprint = AllomorphReferenceFootprintReader.Read(_cache, [_retired.Guid]);

        Assert.DoesNotContain(footprint.ReferenceFields,
            field => field.DeclaringClass == "MoMorphSynAnalysis" && field.Name == "OwningEntry");
        Assert.DoesNotContain(footprint.Unavailable,
            route => route.Contains("MoMorphSynAnalysis.OwningEntry", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingDestinationsNameExactDistinctApprovedAnalysesAndAdHocRules()
    {
        var footprint = AllomorphReferenceFootprintReader.Read(_cache, [_retired.Guid]);
        var intent = new SIL.Motif.Contract.Retirement.RetireAllomorphIntent("entry", SIL.Motif.Contract.Retirement.AllomorphRetirementScope.Affix, [], [], [], []);

        var diagnostics = AllomorphReferenceFootprintReader.Diagnose(footprint, intent);

        Assert.Equal(2, diagnostics.UnresolvedApprovedAnalyses);
        Assert.Equal(2, diagnostics.UnresolvedAdhocRules);
        Assert.Contains("2 Approved analyses and 2 ad hoc rules", diagnostics.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostics.UnresolvedReferences, item => item.Kind == "bundle-morph" && item.Opinion == "approved");
        Assert.Contains(diagnostics.UnresolvedReferences, item => item.IsCustom);
        Assert.Contains(diagnostics.UnresolvedReferences, item => item.SourceClass == "LexDb");
        Assert.Equal(1, diagnostics.UnsupportedCustomReferences);
        Assert.Equal(1, diagnostics.UnsupportedOtherReferences);
        Assert.Equal(footprint.References.Count, diagnostics.Classifications.Count);
        Assert.All(diagnostics.Classifications, item => Assert.Contains(item.Disposition,
            new[] { "moved", "removed-with-the-graph", "blocking" }));
        Assert.Contains(diagnostics.Classifications, item => item.Reference.IsCustom &&
            item.Disposition == "blocking" && item.Reason.Length > 0);
        Assert.Contains(diagnostics.Classifications, item => item.Reference.Field == "AlternateForms" &&
            item.Disposition == "removed-with-the-graph");
        Assert.Contains(diagnostics.Classifications, item => item.Reference.SourceClass == "LexDb" &&
            item.Reference.Field == "AllomorphIndex" && item.Disposition == "blocking" && item.Reason.Length > 0);
    }

    [Fact]
    public void ANewIncomingReferenceChangesTheFrozenCensusDigest()
    {
        var before = AllomorphReferenceFootprintReader.Read(_cache, [_retired.Guid]);

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var rule = _cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
            _cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(rule);
            rule.FirstAllomorphRA = _retired;
        });

        var after = AllomorphReferenceFootprintReader.Read(_cache, [_retired.Guid]);

        Assert.NotEqual(before.Digest, after.Digest);
        Assert.Equal(before.Counts.AdhocOccurrences + 1, after.Counts.AdhocOccurrences);
    }

    private static (IMoAffixAllomorph Retired, Guid Wordform) SeedReferences(
        LcmCache cache, SeededProject seed)
    {
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryRepository>().GetObject(seed.FirstEntryId);
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        IMoAffixAllomorph retired = null!;
        var moFormClass = metadata.GetClassIds().Single(id => metadata.GetClassName(id) == "MoForm");
        var customField = 0;
        IWfiWordform wordform = null!;
        var msa = entry.MorphoSyntaxAnalysesOC.Single();
        var otherForm = services.GetInstance<IMoFormRepository>().GetObject(seed.SecondLexemeFormId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            retired = services.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(retired);
            retired.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphPrefix);
            retired.Form.set_String(cache.DefaultVernWs, "retirement-");
            retired.MsEnvFeaturesOA = services.GetInstance<IFsFeatStrucFactory>().Create();
            customField = metadata.AddCustomField("LexEntry", "MotifRetirementReference",
                CellarPropertyType.ReferenceAtomic, moFormClass);
            wordform = services.GetInstance<IWfiWordformFactory>().Create(
                TsStringUtils.MakeString("retirement-word", cache.DefaultVernWs));
            var first = AddAnalysis(cache, wordform, msa, retired, retired, otherForm);
            var second = AddAnalysis(cache, wordform, msa, retired);
            var disapproved = AddAnalysis(cache, wordform, msa, retired);
            _ = AddAnalysis(cache, wordform, msa, retired);
            var unaffected = AddAnalysis(cache, wordform, msa, otherForm);
            cache.LangProject.DefaultUserAgent.SetEvaluation(first, Opinions.approves);
            cache.LangProject.DefaultUserAgent.SetEvaluation(second, Opinions.approves);
            cache.LangProject.DefaultUserAgent.SetEvaluation(disapproved, Opinions.disapproves);
            cache.LangProject.DefaultUserAgent.SetEvaluation(unaffected, Opinions.approves);

            cache.DomainDataByFlid.SetObjProp(entry.Hvo, customField, retired.Hvo);
            AddAdHocReferences(cache, retired);
            AddLexDbReference(cache, retired, metadata);
        });

        var judgmentField = NotebookJudgmentFixture.InitializeReservedField(cache);
        var recordId = Guid.Parse("00000000-0000-0000-0000-000000000701");
        var judgment = new HumanJudgment(CanonicalId.FromGuid(cache.LangProject.Guid).Value,
            CanonicalId.FromGuid(recordId).Value, CanonicalId.FromGuid(recordId).Value, [],
            new DispositionJudgment(
                new ObjectJudgmentSubject(new("MoAffixAllomorph", CanonicalId.FromGuid(retired.Guid).Value)),
                "P-allo-alternation-family", ParsimonyDispositionKind.Keep, "sha256:" + new string('a', 64),
                "retirement-test-v1", "retired form", "Unwritten phonological rules"));
        NotebookJudgmentFixture.AddRecord(cache, recordId, judgmentField,
            HumanJudgmentCodec.Format(judgment));
        var negativeRecordId = Guid.Parse("00000000-0000-0000-0000-000000000703");
        var negativeCaseId = CanonicalId.FromGuid(Guid.Parse("00000000-0000-0000-0000-000000000704")).Value;
        var negativeJudgment = new HumanJudgment(CanonicalId.FromGuid(cache.LangProject.Guid).Value,
            CanonicalId.FromGuid(negativeRecordId).Value, CanonicalId.FromGuid(negativeRecordId).Value, [],
            new SIL.Motif.Contract.HumanJudgments.ReviewedNegativeJudgment(negativeCaseId,
                cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs), "retirement-", "test context",
                new SIL.Motif.Contract.HumanJudgments.ReadingNegativeTarget([
                    new SIL.Motif.Contract.HumanJudgments.NegativeJudgmentMorph(
                        new SIL.Motif.Contract.Responses.ParseMorph(CanonicalId.FromGuid(retired.Guid).Value,
                            CanonicalId.FromGuid(msa.Guid).Value, null, null), null, "retirement-", "test MSA")
                ])), Actor: new SIL.Motif.Contract.HumanJudgments.JudgmentActor(
                    SIL.Motif.Contract.HumanJudgments.JudgmentActorKind.Human));
        NotebookJudgmentFixture.AddRecord(cache, negativeRecordId, judgmentField,
            HumanJudgmentCodec.Format(negativeJudgment));
        return (retired, wordform.Guid);
    }

    private static IWfiAnalysis AddAnalysis(LcmCache cache, IWfiWordform wordform,
        IMoMorphSynAnalysis msa, params IMoForm[] forms)
    {
        var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
        wordform.AnalysesOC.Add(analysis);
        foreach (var form in forms)
        {
            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = form;
            bundle.MsaRA = msa;
        }
        return analysis;
    }

    private static void AddAdHocReferences(LcmCache cache, IMoForm retired)
    {
        var root = cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC;
        var flat = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
        root.Add(flat);
        flat.FirstAllomorphRA = retired;
        flat.RestOfAllosRS.Add(retired);
        flat.RestOfAllosRS.Add(retired);
        flat.AllomorphsRS.Add(retired);
        flat.Disabled = true;

        var group = cache.ServiceLocator.GetInstance<IMoAdhocProhibGrFactory>().Create();
        root.Add(group);
        var grouped = cache.ServiceLocator.GetInstance<IMoAlloAdhocProhibFactory>().Create();
        group.MembersOC.Add(grouped);
        grouped.FirstAllomorphRA = retired;
    }

    private static void AddLexDbReference(LcmCache cache, IMoForm retired, IFwMetaDataCacheManaged metadata)
    {
        var field = metadata.GetFieldIds().Single(id => metadata.GetOwnClsName(id) == "LexDb" &&
            metadata.GetFieldName(id) == "AllomorphIndex");
        var owner = cache.LangProject.LexDbOA;
        var count = cache.DomainDataByFlid.get_VecSize(owner.Hvo, field);
        var items = Enumerable.Range(0, count).Select(index => cache.DomainDataByFlid.get_VecItem(owner.Hvo, field, index)).ToList();
        if (!items.Contains(retired.Hvo)) items.Add(retired.Hvo);
        cache.DomainDataByFlid.Replace(owner.Hvo, field, 0, count, items.ToArray(), items.Count);
    }

    private static string ProjectObjectDigest(LcmCache cache) => string.Join('\n',
        cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances()
            .Select(item => $"{item.Guid:D}|{item.ClassID}|{item.Owner?.Guid:D}")
            .Order(StringComparer.Ordinal));
}
