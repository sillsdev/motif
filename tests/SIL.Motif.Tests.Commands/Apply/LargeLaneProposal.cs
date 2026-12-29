using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Retirement;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Apply;

/// <summary>
/// A project and a Draft shaped like a large lane's: many new stems and derived words, changed affix glosses, retargeted
/// analyses and reviewed judgments.
/// </summary>
internal static class LargeLaneProposal
{
    internal sealed record Shape(int Stems, int Derived, int Glosses, int Retargets, int Judgments);

    /// <summary>Seeds what the Draft changes into a copy of the pristine project, and returns the copy with the Draft.</summary>
    public static (string Path, Proposal Proposal) Build(PristineProjectFixture pristine, Shape shape)
    {
        var path = pristine.CopyProjectFile();
        var creating = new CreatingProposal(pristine);
        var operations = new List<OperationEnvelope>(creating.SetupOperations);
        var retargeted = new List<(Guid Bundle, Guid Retired, Guid Replacement, int Group)>();
        var suffixes = new List<(Guid Sense, Guid Form)>();
        var groups = Math.Max(1, shape.Retargets / 100);
        var judgments = new List<OperationEnvelope>();

        using (var lease = SIL.Motif.Host.LcmUtils.ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadCacheForWrite(path, lease))
        {
            NotebookJudgmentFixture.InitializeReservedField(cache);
            var vernacular = cache.DefaultVernWs;
            var analysis = cache.DefaultAnalWs;
            var services = cache.ServiceLocator;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var suffix = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
                var category = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
                var stem = services.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
                var stemText = stem.LexemeFormOA.Form.get_String(vernacular).Text ?? "stem";

                (ILexEntry Entry, IMoInflAffMsa Msa) Affix(string form)
                {
                    var entry = services.GetInstance<ILexEntryFactory>().Create();
                    var lexeme = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                    entry.LexemeFormOA = lexeme;
                    lexeme.MorphTypeRA = suffix;
                    lexeme.Form.set_String(vernacular, form);
                    var msa = services.GetInstance<IMoInflAffMsaFactory>().Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = category;
                    var sense = services.GetInstance<ILexSenseFactory>().Create();
                    entry.SensesOS.Add(sense);
                    sense.MorphoSyntaxAnalysisRA = msa;
                    sense.Gloss.set_String(analysis, "suffix " + form);
                    return (entry, msa);
                }

                var notebookTypes = cache.LangProject.ResearchNotebookOA;
                if (notebookTypes.RecTypesOA is null)
                    notebookTypes.RecTypesOA = services.GetInstance<ICmPossibilityListFactory>().Create();
                if (notebookTypes.RecTypesOA.PossibilitiesOS.Count == 0)
                    notebookTypes.RecTypesOA.PossibilitiesOS.Add(services.GetInstance<ICmPossibilityFactory>().Create());

                for (var index = 0; index < shape.Glosses; index++)
                {
                    var (entry, _) = Affix("wa" + index);
                    suffixes.Add((entry.SensesOS[0].Guid, entry.LexemeFormOA.Guid));
                }

                for (var group = 0; group < groups; group++)
                {
                    var form = "zu" + group;
                    var (entry, msa) = Affix(form);
                    var retired = services.GetInstance<IMoAffixAllomorphFactory>().Create();
                    entry.AlternateFormsOS.Add(retired);
                    retired.MorphTypeRA = suffix;
                    retired.Form.set_String(vernacular, form + "y");
                    for (var use = group; use < shape.Retargets; use += groups)
                    {
                        var wordform = services.GetInstance<IWfiWordformFactory>()
                            .Create(TsStringUtils.MakeString(stemText + form + "y" + use, vernacular));
                        var reading = services.GetInstance<IWfiAnalysisFactory>().Create();
                        wordform.AnalysesOC.Add(reading);
                        reading.CategoryRA = category;
                        var first = services.GetInstance<IWfiMorphBundleFactory>().Create();
                        reading.MorphBundlesOS.Add(first);
                        first.MorphRA = stem.LexemeFormOA;
                        first.MsaRA = stem.MorphoSyntaxAnalysesOC.First();
                        first.Form.set_String(vernacular, stemText);
                        var second = services.GetInstance<IWfiMorphBundleFactory>().Create();
                        reading.MorphBundlesOS.Add(second);
                        second.MorphRA = retired;
                        second.MsaRA = msa;
                        second.Form.set_String(vernacular, form + "y");
                        cache.LangProject.DefaultUserAgent.SetEvaluation(reading, Opinions.approves);
                        retargeted.Add((second.Guid, retired.Guid, entry.LexemeFormOA.Guid, group));
                    }
                }
            });
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);

            var censuses = retargeted.Select(item => (item.Group, item.Retired)).Distinct()
                .ToDictionary(item => item.Group, item => AllomorphRetargetCensusReader.ComputeDigest(cache, [item.Retired]));
            foreach (var (bundle, retired, replacement, group) in retargeted)
                operations.Add(new OperationEnvelope(CanonicalId.Mint(), AllomorphRetargetOperationKinds.SetBundleMorph,
                    target: CanonicalId.FromGuid(bundle),
                    after: JsonSerializer.SerializeToElement(new
                    {
                        retiredForms = new[] { CanonicalId.FromGuid(retired).Value },
                        censusDigest = censuses[group],
                        retiredForm = CanonicalId.FromGuid(retired).Value,
                        replacement = CanonicalId.FromGuid(replacement).Value,
                    })));

            var notebook = cache.LangProject.ResearchNotebookOA;
            var recordType = CanonicalId.FromGuid(notebook.RecTypesOA.PossibilitiesOS[0].Guid);
            var analysisTag = cache.WritingSystemFactory.GetStrFromWs(analysis);
            var vernacularTag = cache.WritingSystemFactory.GetStrFromWs(vernacular);
            var projectId = CanonicalId.FromGuid(cache.LangProject.Guid).Value;
            var proposalId = CanonicalId.Mint();
            for (var index = 0; index < shape.Judgments; index++)
            {
                var revision = CanonicalId.Mint();
                var caseId = CanonicalId.Mint().Value;
                var judgment = new HumanJudgment(projectId, caseId, revision.Value, [],
                    new ReviewedNegativeJudgment(caseId, vernacularTag, "xx" + index, "synthetic",
                        new SurfaceNegativeTarget(), null, null), "synthetic reason",
                    new JudgmentActor(JudgmentActorKind.Human, "test", "Test"), DateTimeOffset.UnixEpoch,
                    new JudgmentSource(null, proposalId.Value), false);
                judgments.AddRange(JudgmentRecordOperations.Build(judgment, recordType,
                    CanonicalId.FromGuid(notebook.Guid), "Reviewed negative: xx" + index, analysisTag,
                    () => CanonicalId.Mint(), "A synthetic judgment."));
            }
        }

        for (var index = 0; index < suffixes.Count; index++)
        {
            var (sense, form) = suffixes[index];
            operations.Add(new OperationEnvelope(CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
                target: CanonicalId.FromGuid(sense),
                after: JsonSerializer.SerializeToElement(new { ws = "en", text = "changed suffix " + index })));
        }

        var derived = DerivedTemplate(pristine, creating);
        var number = 0;
        for (var index = 0; index < shape.Derived; index++) operations.AddRange(CreatingProposal.Copy(derived, number++));
        for (var index = 0; index < shape.Stems - shape.Derived; index++)
            operations.AddRange(CreatingProposal.Copy(creating.StemTemplate, number++));
        operations.AddRange(judgments);
        var versions = operations.Select(operation => operation.Kind.Split('/')[0]).Distinct(StringComparer.Ordinal)
            .ToDictionary(group => group, _ => "1.0");
        return (path, new Proposal(versions, CanonicalId.Mint(), null, operations));
    }

    // A new stem and a word derived from it, so that each derived word has a component of its own.
    private static IReadOnlyList<OperationEnvelope> DerivedTemplate(PristineProjectFixture pristine, CreatingProposal creating)
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var type = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem);
        List<OperationEnvelope> Entry(string form, LexicalComplexForm? complex)
        {
            List<OperationEnvelope> built = [.. AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent(
                form, vernacular, type, "derived " + form, analysis,
                new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category), ComplexForm: complex))];
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var operation in OperationExecutionOrder.Sort(built))
                    OperationEffectCapture.Apply(
                        OperationHandlerRegistry.Resolve(operation.Kind, "test fixture"), cache, operation, []);
            });
            return built;
        }

        var root = Entry("dada", null);
        var rootId = root.First(operation => operation.Kind == LexDbEntriesOperationKinds.Create).EntityId!.Value;
        return [.. root, .. Entry("dadani", new LexicalComplexForm([rootId]))];
    }
}
