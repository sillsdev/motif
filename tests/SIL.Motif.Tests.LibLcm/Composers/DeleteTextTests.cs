using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary><c>texts/text/delete</c>: the Text goes with the words only it held, and the saved file names neither.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class DeleteTextTests(PristineProjectFixture pristine)
{
    private const string Kind = "texts/text/delete";
    private const string HeldOut = "zzheldout";
    private const string Shared = "zzshared";
    private const string Approved = "zzapproved";
    private const string Title = "zzevaluationtitle";

    private static OperationEnvelope Delete(IText text) => new(CanonicalId.Mint(), Kind, null,
        CanonicalId.FromGuid(text.Guid), JsonSerializer.SerializeToElement(new { }));

    private static IWfiWordform Word(LcmCache cache, string form) => cache.ServiceLocator
        .GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(form, cache.DefaultVernWs));

    private static IText NewText(LcmCache cache, string title, params IWfiWordform[] words)
    {
        var services = cache.ServiceLocator;
        var text = services.GetInstance<ITextFactory>().Create();
        text.Name.set_String(cache.DefaultAnalWs, title);
        var contents = services.GetInstance<IStTextFactory>().Create();
        text.ContentsOA = contents;
        var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
        contents.ParagraphsOS.Add(paragraph);
        paragraph.Contents = TsStringUtils.MakeString(
            string.Join(" ", words.Select(word => word.Form.get_String(cache.DefaultVernWs).Text)), cache.DefaultVernWs);
        var segment = paragraph.SegmentsOS.Count > 0 ? paragraph.SegmentsOS[0]
            : services.GetInstance<ISegmentFactory>().Create(paragraph, 0, cache, Guid.NewGuid());
        foreach (var word in words) segment.AnalysesRS.Add(word);
        return text;
    }

    private sealed record Seeded(IText Text, IText Other, IWfiWordform HeldOut, IWfiWordform Shared, IWfiWordform Approved);

    private static Seeded Seed(LcmCache cache)
    {
        Seeded seeded = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var heldOut = Word(cache, HeldOut);
            var shared = Word(cache, Shared);
            var approved = Word(cache, Approved);
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            approved.AnalysesOC.Add(analysis);
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
            seeded = new(NewText(cache, Title, heldOut, shared, approved), NewText(cache, "zzkepttext", shared),
                heldOut, shared, approved);
        });
        return seeded;
    }

    [Fact]
    public void TheDryRunNamesWhatGoesAndWhyAWordStays()
    {
        using var cache = pristine.NewScratch();
        var seeded = Seed(cache);

        var dry = ScratchDryRun.Of(cache, Proposal([Delete(seeded.Text)]));

        var effect = Assert.Single(dry.ExpectedEffects, item => item.Field == "texts/text/deletion");
        Assert.Contains(HeldOut, effect.Before[CanonicalId.FromGuid(seeded.HeldOut.Guid).Value], StringComparison.Ordinal);
        Assert.Contains("approve", effect.After[CanonicalId.FromGuid(seeded.Approved.Guid).Value], StringComparison.Ordinal);
        Assert.Contains("another Text", effect.After[CanonicalId.FromGuid(seeded.Shared.Guid).Value], StringComparison.Ordinal);
        Assert.True(seeded.Text.IsValidObject);
    }

    [Fact]
    public void ApplyRemovesTheTextAndItsOwnWordsAndTheSavedFileHasNoTraceOrDanglingReference()
    {
        using var cache = pristine.NewScratch();
        var seeded = Seed(cache);
        var (textId, heldOutId) = (seeded.Text.Guid, seeded.HeldOut.Guid);

        ApplyOps(cache, [Delete(seeded.Text)]);
        new FwDataProjectLoader().Save(cache);

        var repository = cache.ServiceLocator.ObjectRepository;
        Assert.False(repository.IsValidObjectId(textId));
        Assert.False(repository.IsValidObjectId(heldOutId));
        Assert.True(seeded.Shared.IsValidObject);
        Assert.True(seeded.Approved.IsValidObject);
        var file = File.ReadAllText(cache.ProjectId.Path);
        Assert.DoesNotContain(HeldOut, file, StringComparison.Ordinal);
        Assert.DoesNotContain(Title, file, StringComparison.Ordinal);
        var records = Regex.Matches(file, "<rt [^>]*?guid=\"([^\"]+)\"").Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(Regex.Matches(file, "<objsur [^>]*?guid=\"([^\"]+)\""),
            match => Assert.Contains(match.Groups[1].Value, records));
    }

    [Fact]
    public void AHyperlinkToTheDeletedTextIsTakenOffAndItsWordsStay()
    {
        using var cache = pristine.NewScratch();
        var seeded = Seed(cache);
        IStTxtPara linking = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var record = services.GetInstance<IRnGenericRecFactory>().Create();
            var notebook = cache.LangProject.ResearchNotebookOA;
            notebook.RecordsOC.Add(record);
            record.DiscussionOA = services.GetInstance<IStTextFactory>().Create();
            linking = services.GetInstance<IStTxtParaFactory>().Create();
            record.DiscussionOA.ParagraphsOS.Add(linking);
            var builder = TsStringUtils.MakeString("see the list", cache.DefaultAnalWs).GetBldr();
            builder.SetStrPropValue(4, 12, (int)FwTextPropType.ktptObjData,
                (char)FwObjDataTypes.kodtExternalPathName + "silfw://localhost/link?guid=" + seeded.Text.Guid);
            linking.Contents = builder.GetString();
        });

        ApplyOps(cache, [Delete(seeded.Text)]);

        Assert.Equal("see the list", linking.Contents.Text);
        for (var run = 0; run < linking.Contents.RunCount; run++)
            Assert.Null(linking.Contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData));
    }

    [Fact]
    public void AMotifWrittenTextIsRefused()
    {
        using var cache = pristine.NewScratch();
        var seeded = Seed(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.GenreListOA ??= cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            var genre = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>()
                .Create(MotifGenre.Id, cache.LangProject.GenreListOA);
            seeded.Text.GenresRC.Add(genre);
        });

        var refusal = Assert.ThrowsAny<Exception>(() => ScratchDryRun.Of(cache, Proposal([Delete(seeded.Text)])));

        Assert.Contains("word decision", refusal.Message, StringComparison.Ordinal);
    }
}
