using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Review;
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

    // A Text as people write them: tokens repeat, and are words, analyses, glosses or punctuation.
    private static IText RunningText(LcmCache cache, string title, params IAnalysis[][] paragraphs)
    {
        var services = cache.ServiceLocator;
        var text = services.GetInstance<ITextFactory>().Create();
        text.Name.set_String(cache.DefaultAnalWs, title);
        var contents = services.GetInstance<IStTextFactory>().Create();
        text.ContentsOA = contents;
        foreach (var tokens in paragraphs)
        {
            var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            contents.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(string.Join(" ", tokens.Select(token =>
                token is IPunctuationForm mark ? mark.Form.Text
                    : token.Wordform.Form.get_String(cache.DefaultVernWs).Text)), cache.DefaultVernWs);
            var segment = paragraph.SegmentsOS.Count > 0 ? paragraph.SegmentsOS[0]
                : services.GetInstance<ISegmentFactory>().Create(paragraph, 0, cache, Guid.NewGuid());
            segment.AnalysesRS.Clear();
            foreach (var token in tokens) segment.AnalysesRS.Add(token);
        }
        return text;
    }

    private static IPunctuationForm FullStop(LcmCache cache)
    {
        var mark = cache.ServiceLocator.GetInstance<IPunctuationFormFactory>().Create();
        mark.Form = TsStringUtils.MakeString(".", cache.DefaultVernWs);
        return mark;
    }

    private static (IWfiAnalysis Analysis, IWfiGloss Gloss) Unjudged(LcmCache cache, IWfiWordform word)
    {
        var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
        word.AnalysesOC.Add(analysis);
        var gloss = cache.ServiceLocator.GetInstance<IWfiGlossFactory>().Create();
        analysis.MeaningsOC.Add(gloss);
        gloss.Form.set_String(cache.DefaultAnalWs, "nobody's gloss");
        return (analysis, gloss);
    }

    private static IEnumerable<string> Listed(IEnumerable<ExpectedEffect> effects, Guid id) => effects
        .SelectMany(effect => effect.After).Where(item => item.Key == CanonicalId.FromGuid(id).Value)
        .Select(item => item.Value);

    [Fact]
    public void ATextThatUsesAWordAgainAndAgainIsDeleted()
    {
        using var cache = pristine.NewScratch();
        IText gone = null!;
        IWfiWordform twice = null!, shared = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            twice = Word(cache, HeldOut);
            shared = Word(cache, Shared);
            var (analysis, gloss) = Unjudged(cache, twice);
            var stop = FullStop(cache);
            gone = RunningText(cache, Title, [twice, twice, analysis, gloss, stop], [shared, twice, shared, stop]);
            RunningText(cache, "zzkepttext", [shared, shared, stop]);
        });
        var twiceId = twice.Guid;

        ApplyOps(cache, [Delete(gone)]);

        Assert.False(cache.ServiceLocator.ObjectRepository.IsValidObjectId(twiceId));
        Assert.True(shared.IsValidObject);
    }

    [Fact]
    public void AnAssistantsDisapprovalKeepsTheWord()
    {
        using var cache = pristine.NewScratch();
        IText gone = null!;
        IWfiWordform word = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            word = Word(cache, HeldOut);
            var (analysis, _) = Unjudged(cache, word);
            var assistant = cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create(MotifAssistantAgent.IdentityOf(
                cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version));
            cache.LangProject.AnalyzingAgentsOC.Add(assistant);
            assistant.Human = false;
            assistant.SetEvaluation(analysis, Opinions.disapproves);
            gone = RunningText(cache, Title, [word]);
        });

        ApplyOps(cache, [Delete(gone)]);

        Assert.True(word.IsValidObject);
    }

    [Fact]
    public void AWordOfTwoTextsDeletedTogetherGoesAndIsNeverSaidToStay()
    {
        using var cache = pristine.NewScratch();
        IText first = null!, second = null!;
        IWfiWordform shared = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            shared = Word(cache, Shared);
            first = RunningText(cache, Title, [shared]);
            second = RunningText(cache, "zzsecondtext", [shared, shared]);
        });
        var sharedId = shared.Guid;
        var both = Proposal([Delete(first), Delete(second)]);

        var dry = ScratchDryRun.Of(cache, both);

        Assert.Empty(Listed(dry.ExpectedEffects, sharedId));
        ApplyOps(cache, [Delete(first), Delete(second)]);
        Assert.False(cache.ServiceLocator.ObjectRepository.IsValidObjectId(sharedId));
    }

    [Fact]
    public void AWordAnotherNeverSegmentedTextSpellsIsKept()
    {
        using var cache = pristine.NewScratch();
        IText gone = null!;
        IWfiWordform word = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            word = Word(cache, HeldOut);
            gone = RunningText(cache, Title, [word]);
            var other = RunningText(cache, "zzrawtext", [FullStop(cache)]);
            var paragraph = (IStTxtPara)other.ContentsOA.ParagraphsOS[0];
            paragraph.SegmentsOS.Clear();
            paragraph.Contents = TsStringUtils.MakeString($"and {HeldOut} again", cache.DefaultVernWs);
        });

        ApplyOps(cache, [Delete(gone)]);

        Assert.True(word.IsValidObject);
    }

    [Fact]
    public void TheDryRunShowsWhatAPersonShouldSeeBeforeApplying()
    {
        using var cache = pristine.NewScratch();
        IText gone = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var analWs = cache.DefaultAnalWs;
            var word = Word(cache, HeldOut);
            var (_, gloss) = Unjudged(cache, word);
            gone = RunningText(cache, Title, [word, FullStop(cache)], [gloss]);
            gone.Source.set_String(analWs, "Source Bea");
            gone.Description.set_String(analWs, "Described by Cy");
            cache.LangProject.GenreListOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var genre = services.GetInstance<ICmPossibilityFactory>().Create(Guid.NewGuid(), cache.LangProject.GenreListOA);
            genre.Name.set_String(analWs, "Folktale");
            gone.GenresRC.Add(genre);
            gone.MediaFilesOA = services.GetInstance<ICmMediaContainerFactory>().Create();
            var media = services.GetInstance<ICmMediaURIFactory>().Create();
            gone.MediaFilesOA.MediaURIsOC.Add(media);
            media.MediaURI = "file://clip.wav";
            cache.LangProject.PeopleOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var speaker = services.GetInstance<ICmPersonFactory>().Create();
            cache.LangProject.PeopleOA.PossibilitiesOS.Add(speaker);
            speaker.Name.set_String(analWs, "Speaker Ann");
            var segment = ((IStTxtPara)gone.ContentsOA.ParagraphsOS[0]).SegmentsOS[0];
            segment.MediaURIRA = media;
            segment.BeginTimeOffset = "0";
            segment.EndTimeOffset = "900";
            segment.SpeakerRA = speaker;
            segment.FreeTranslation.set_String(analWs, TsStringUtils.MakeString("a free translation", analWs));
            var note = services.GetInstance<INoteFactory>().Create();
            segment.NotesOS.Add(note);
            note.Content.set_String(analWs, TsStringUtils.MakeString("a note's words", analWs));
        });

        var dry = ScratchDryRun.Of(cache, Proposal([Delete(gone)]));

        var summary = Assert.Single(dry.ExpectedEffects, item => item.Field == "texts/text/deletion")
            .Preview!.Value.GetProperty("summary").GetString()!;
        foreach (var seen in new[]
        {
            Title, "Source Bea", "Described by Cy", "Folktale", "2 paragraphs", "2 words", "clip.wav",
            "1 time-aligned segment", "Speaker Ann", "a free translation", "a note's words", "1 unjudged analysis",
            "1 unjudged gloss", "Only a person may Apply", "Links in notes and definitions were not searched",
        })
            Assert.Contains(seen, summary, StringComparison.Ordinal);
        var warning = Assert.Single(dry.ExpectedEffects, item => item.Field == ExpectedEffect.WarningField &&
            item.After["warning"].StartsWith("dry-run.text-delete", StringComparison.Ordinal));
        Assert.Equal($"dry-run.text-delete: only a person may Apply the deletion of Text \"{Title}\". " +
            "With it go 1 translation, 1 note, 1 media file, 1 time-aligned segment.", warning.After["warning"]);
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

    [Fact]
    public void CanAgentDeleteRequiresMotifCorpusMarkerAndZeroPersonWorkOrApprovedWords()
    {
        using var cache = pristine.NewScratch();
        IText unmarked = null!, ownedClean = null!, ownedWithNote = null!, ownedWithApprovedWord = null!, motifInternal = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var lists = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>();
            var possibilities = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>();
            cache.LangProject.GenreListOA ??= lists.Create();
            var corpusGenre = possibilities.Create(MotifCorpusGenre.Id, cache.LangProject.GenreListOA);
            var internalGenre = possibilities.Create(MotifGenre.Id, cache.LangProject.GenreListOA);

            unmarked = NewText(cache, "unmarked", Word(cache, "zzunmarked"));
            ownedClean = NewText(cache, "owned-clean", Word(cache, "zzclean"));
            ownedClean.GenresRC.Add(corpusGenre);

            ownedWithNote = NewText(cache, "owned-note", Word(cache, "zznote"));
            ownedWithNote.GenresRC.Add(corpusGenre);
            var seg = ownedWithNote.ContentsOA!.ParagraphsOS.OfType<IStTxtPara>().Single().SegmentsOS[0];
            seg.NotesOS.Add(cache.ServiceLocator.GetInstance<INoteFactory>().Create());

            var approved = Word(cache, "zzjudged");
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            approved.AnalysesOC.Add(analysis);
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
            ownedWithApprovedWord = NewText(cache, "owned-approved", approved);
            ownedWithApprovedWord.GenresRC.Add(corpusGenre);

            motifInternal = NewText(cache, "internal", Word(cache, "zzinternal"));
            motifInternal.GenresRC.Add(internalGenre);
        });

        Assert.False(TextDeletion.Of(cache, unmarked).CanAgentDelete);
        Assert.True(TextDeletion.Of(cache, ownedClean).CanAgentDelete);
        Assert.False(TextDeletion.Of(cache, ownedWithNote).CanAgentDelete);
        Assert.False(TextDeletion.Of(cache, ownedWithApprovedWord).CanAgentDelete);
        Assert.False(TextDeletion.Of(cache, motifInternal).CanAgentDelete);

        var dry = ScratchDryRun.Of(cache, Proposal([Delete(ownedClean)]));
        var warning = Assert.Single(dry.ExpectedEffects, item => item.Field == ExpectedEffect.WarningField &&
            item.After["warning"].StartsWith("dry-run.text-delete", StringComparison.Ordinal));
        Assert.Contains("an agent may Apply this deletion", warning.After["warning"], StringComparison.Ordinal);
    }

    [Fact]
    public void CanAgentDeleteRefusesSecondHumanAgentMediaSpeakerTimeAlignmentAndIncomingHyperlink()
    {
        using var cache = pristine.NewScratch();
        IText withOtherHuman = null!, withMedia = null!, withSpeaker = null!, withAlignment = null!, withHyperlink = null!;
        IWfiWordform otherHumanWord = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            cache.LangProject.GenreListOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var corpusGenre = services.GetInstance<ICmPossibilityFactory>().Create(MotifCorpusGenre.Id, cache.LangProject.GenreListOA);

            var secondHuman = services.GetInstance<ICmAgentFactory>().Create();
            cache.LangProject.AnalyzingAgentsOC.Add(secondHuman);
            secondHuman.Human = true;
            otherHumanWord = Word(cache, "zzotherhuman");
            var analysis = services.GetInstance<IWfiAnalysisFactory>().Create();
            otherHumanWord.AnalysesOC.Add(analysis);
            secondHuman.SetEvaluation(analysis, Opinions.approves);
            withOtherHuman = NewText(cache, "owned-other-human", otherHumanWord);
            withOtherHuman.GenresRC.Add(corpusGenre);

            withMedia = NewText(cache, "owned-media", Word(cache, "zzmedia"));
            withMedia.GenresRC.Add(corpusGenre);
            withMedia.MediaFilesOA = services.GetInstance<ICmMediaContainerFactory>().Create();
            var media = services.GetInstance<ICmMediaURIFactory>().Create();
            withMedia.MediaFilesOA.MediaURIsOC.Add(media);
            media.MediaURI = "file://owned.wav";

            withSpeaker = NewText(cache, "owned-speaker", Word(cache, "zzspeaker"));
            withSpeaker.GenresRC.Add(corpusGenre);
            cache.LangProject.PeopleOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
            var speaker = services.GetInstance<ICmPersonFactory>().Create();
            cache.LangProject.PeopleOA.PossibilitiesOS.Add(speaker);
            withSpeaker.ContentsOA!.ParagraphsOS.OfType<IStTxtPara>().Single().SegmentsOS[0].SpeakerRA = speaker;

            withAlignment = NewText(cache, "owned-aligned", Word(cache, "zzaligned"));
            withAlignment.GenresRC.Add(corpusGenre);
            var seg = withAlignment.ContentsOA!.ParagraphsOS.OfType<IStTxtPara>().Single().SegmentsOS[0];
            seg.BeginTimeOffset = "100";
            seg.EndTimeOffset = "200";

            withHyperlink = NewText(cache, "owned-linked", Word(cache, "zzlinked"));
            withHyperlink.GenresRC.Add(corpusGenre);
            var record = services.GetInstance<IRnGenericRecFactory>().Create();
            cache.LangProject.ResearchNotebookOA.RecordsOC.Add(record);
            record.DiscussionOA = services.GetInstance<IStTextFactory>().Create();
            var linking = services.GetInstance<IStTxtParaFactory>().Create();
            record.DiscussionOA.ParagraphsOS.Add(linking);
            var builder = TsStringUtils.MakeString("link", cache.DefaultAnalWs).GetBldr();
            builder.SetStrPropValue(0, 4, (int)FwTextPropType.ktptObjData,
                (char)FwObjDataTypes.kodtExternalPathName + "silfw://localhost/link?guid=" + withHyperlink.Guid);
            linking.Contents = builder.GetString();
        });

        var otherHumanPlan = TextDeletion.Of(cache, withOtherHuman);
        Assert.True(otherHumanPlan.HasHumanApprovedWords);
        Assert.False(otherHumanPlan.CanAgentDelete);
        Assert.Contains(otherHumanPlan.Kept, item => item.Word.Guid == otherHumanWord.Guid);
        Assert.False(TextDeletion.Of(cache, withMedia).CanAgentDelete);
        Assert.False(TextDeletion.Of(cache, withSpeaker).CanAgentDelete);
        Assert.False(TextDeletion.Of(cache, withAlignment).CanAgentDelete);
        Assert.False(TextDeletion.Of(cache, withHyperlink).CanAgentDelete);
    }
}
