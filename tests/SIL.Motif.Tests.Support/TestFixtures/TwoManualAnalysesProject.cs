using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Host.LcmUtils;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Adds a second word form with its own approved analysis (one morph, where
/// <see cref="SeededProject.AnalysedWordForm"/> has two), so a word filter has two different answers to tell apart.
/// </summary>
public static class TwoManualAnalysesProject
{
    public const string OtherWordForm = "motifother";

    /// <summary>Seeds the text, adds the second word and saves; the project then holds two words with manual analyses.</summary>
    public static string Create(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        var text = SeededProject.SeedText(cache, pristine.Seed);
        var services = cache.ServiceLocator;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var segment = services.GetInstance<ISegmentRepository>().GetObject(text.SecondSegmentId);
            var entry = services.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            var wordform = services.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(OtherWordForm, cache.DefaultVernWs));
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = services.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = entry.LexemeFormOA;
            bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
            bundle.SenseRA = entry.SensesOS[0];
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
            segment.AnalysesRS.Add(analysis);
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return cache.ProjectId.Path;
    }
}
