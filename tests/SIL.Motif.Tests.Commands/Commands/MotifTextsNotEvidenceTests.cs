using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Sources;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A Text of the Genre "Motif" is in no count, and is still listed and read when named.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class MotifTextsNotEvidenceTests(PristineProjectFixture pristine)
{
    private const string OnlyInTheNewText = "motifonlyhere";
    private const string InNoText = "motifnowhere";

    [Fact]
    public void AMotifTextChangesNoCountAndTheSameTextWithoutTheGenreDoes()
    {
        using var cache = pristine.NewScratch();
        var seeded = SeededProject.SeedText(cache, pristine.Seed);
        Do(cache, () => Wordform(cache, InNoText));
        var before = Counts(cache);

        var added = AddText(cache, SeededProject.AnalysedWordForm, OnlyInTheNewText);
        // A person renamed the Genre: its id still says whose Text this is.
        Do(cache, () => added.GenresRC.Add(Genre(cache, CountedTexts.MotifGenreId, "Motiv")));

        Assert.Equal(before, Counts(cache));
        var summary = ProjectSummaryReader.Read(cache);
        Assert.Equal(added.Guid, Assert.Single(summary.UncountedTexts!).TextId);
        Assert.Contains(InNoText, WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, cache));
        Assert.Contains(seeded.TextId, summary.Texts.Select(text => text.TextId));
        var named = Compose(cache, new SelectionRequest(false, [added.Guid], [], false, null));
        Assert.Contains(OnlyInTheNewText, named);
        Assert.Contains(GroupQueryCommand.ReadCorpus(cache, out _, new HashSet<Guid> { added.Guid }),
            word => word.Form == OnlyInTheNewText);

        Do(cache, () => added.GenresRC.Clear());

        Assert.NotEqual(before, Counts(cache));
        Assert.Contains(OnlyInTheNewText, WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, cache));
    }

    [Fact]
    public void AWordAPersonApprovedStaysInAllWordformsWhenItStandsOnlyInAMotifText()
    {
        using var cache = pristine.NewScratch();
        var added = AddText(cache, OnlyInTheNewText);
        Do(cache, () => added.GenresRC.Add(Genre(cache, CountedTexts.MotifGenreId, "Motif")));
        Assert.DoesNotContain(OnlyInTheNewText, WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, cache));

        Do(cache, () =>
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(word => word.Form.VernacularDefaultWritingSystem?.Text == OnlyInTheNewText);
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, SIL.LCModel.Opinions.approves);
        });

        Assert.Contains(OnlyInTheNewText, WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, cache));
    }

    [Fact]
    public void TheFieldWorksTextsSourceHoldsNoMotifText()
    {
        var fwDataPath = pristine.CopyProjectFile();
        using var cache = new FwDataProjectLoader().LoadScratchCopy(fwDataPath);
        var seeded = SeededProject.SeedText(cache, pristine.Seed);
        var added = AddText(cache, OnlyInTheNewText);
        Do(cache, () => added.GenresRC.Add(Genre(cache, CountedTexts.MotifGenreId, "Motif")));
        new FwDataProjectLoader().SavePrivate(cache);
        using var database = MotifDatabase.OpenOwned(fwDataPath + ".motif.db",
            new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath)),
            MotifSchema.CurrentSchema, new Version(1, 0));

        Assert.True(FieldWorksTextsIndex.Build(database, cache,
            cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            ProgressSourceIdentity.Capture(fwDataPath)!));

        var passage = Assert.Single(new SourceIndexRepository(database).ReadPassages(FieldWorksTextsIndex.SourceId));
        Assert.Equal(seeded.TextId.ToString("D"), passage.PassageId);
    }

    [Fact]
    public void AGenreThatIsOnlyNamedMotifLeavesItsTextCounted()
    {
        using var cache = pristine.NewScratch();
        var added = AddText(cache, OnlyInTheNewText);
        Do(cache, () => added.GenresRC.Add(Genre(cache, Guid.NewGuid(), "Motif")));

        Assert.Contains(added.Guid, ProjectSummaryReader.Read(cache).Texts.Select(text => text.TextId));
    }

    [Fact]
    public void ADecisionsTextThatLostItsGenreStillChangesNoCount()
    {
        using var cache = pristine.NewScratch();
        SeededProject.SeedText(cache, pristine.Seed);
        var before = Counts(cache);

        var lost = AddText(cache, MotifTextComposer.TextIdentity("Source", 2).ToGuid(), OnlyInTheNewText);
        Do(cache, () => lost.Name.set_String(cache.DefaultAnalWs, "Motif · Decisions · Source 2"));

        Assert.Equal(before, Counts(cache));
    }

    [Fact]
    public void TextsListAndBaselineCaptureWarnAboutADecisionsTextThatLostItsGenre()
    {
        var fwDataPath = pristine.CopyProjectFile();
        var id = MotifTextComposer.TextIdentity("Source", 1).ToGuid();
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(fwDataPath))
        {
            var text = AddText(cache, id, OnlyInTheNewText);
            Do(cache, () => text.Name.set_String(cache.DefaultAnalWs, "Motif · Decisions · Source"));
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var managedRoot = MachineScope.Scratch("SIL.Motif.MotifTextsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(managedRoot);

        var first = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        var reused = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        var listed = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));

        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        var warning = Assert.Single(listed.Value!.Warnings!);
        Assert.Contains("texts/text/restoreMotifGenre", warning, StringComparison.Ordinal);
        Assert.Equal(warning, Assert.Single(first.Value!.Warnings!));
        Assert.Equal(warning, Assert.Single(reused.Value!.Warnings!));
    }

    [Fact]
    public void AProjectWithoutMotifTextsStoresAndMeasuresWhatItDidBefore()
    {
        using var cache = pristine.NewScratch();
        SeededProject.SeedText(cache, pristine.Seed);
        Do(cache, () => Wordform(cache, InNoText));

        var stored = JsonSerializer.Serialize(ProjectSummaryReader.Read(cache)) +
            JsonSerializer.Serialize(TextWordsProjectionBuilder.Build(cache, CancellationToken.None, includeCoverage: true));

        // Both new members are left out, so the stored rows are byte for byte what they were.
        Assert.DoesNotContain("Uncounted", stored, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NotCounted", stored, StringComparison.OrdinalIgnoreCase);
        var repository = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
        Assert.Equal(repository.AllInstances().Select(word => word.Guid),
            CountedTexts.Wordforms(cache).Select(word => word.Guid));
        Assert.Equal(repository.Count, ProjectSummaryReader.Read(cache).WordformCount);
    }

    [Fact]
    public void TextsListSaysAMotifTextIsNotCountedAndItsWordsAreStillRead()
    {
        var fwDataPath = pristine.CopyProjectFile();
        Guid added;
        using (var cache = new FwDataProjectLoader().LoadScratchCopy(fwDataPath))
        {
            SeededProject.SeedText(cache, pristine.Seed);
            var text = AddText(cache, OnlyInTheNewText);
            Do(cache, () => text.GenresRC.Add(Genre(cache, CountedTexts.MotifGenreId, "Motif")));
            added = text.Guid;
            new FwDataProjectLoader().SavePrivate(cache);
        }
        var managedRoot = MachineScope.Scratch("SIL.Motif.MotifTextsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(managedRoot);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(fwDataPath), managedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);

        var listed = TextInventoryQuery.Query(new TextInventoryRequest(fwDataPath));
        var words = TextWordsQuery.Query(new TextWordsRequest(fwDataPath, [added]));

        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        Assert.DoesNotContain(listed.Value!.Texts, text => text.Id == added);
        Assert.Equal(1, listed.Value.NotCounted!.Total);
        Assert.Equal(added, Assert.Single(listed.Value.NotCounted.Texts).Id);
        Assert.True(words.Succeeded, words.Refusal?.Message);
        Assert.Contains(words.Value!.Words, word => word.Form == OnlyInTheNewText);
    }

    // Every count and default list a reader derives from the project's Texts and wordforms, as one string.
    private string Counts(LcmCache cache)
    {
        var summary = ProjectSummaryReader.Read(cache);
        var projection = TextWordsProjectionBuilder.Build(cache, CancellationToken.None, includeCoverage: true);
        return JsonSerializer.Serialize(new
        {
            summary.WordCount,
            summary.OccurrenceCount,
            summary.WordformCount,
            summary.Wordforms,
            Texts = summary.Texts.Select(text => new { text.TextId, text.OccurrenceCount }),
            AllWordforms = WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, cache)
                .Order(StringComparer.Ordinal),
            // Names no Text and excludes one that does not exist, so it measures every Text.
            EveryText = Compose(cache, new SelectionRequest(false, [], [], false, null)
                { ExcludedTextIds = [Guid.Parse("00000000-0000-0000-0000-000000000001")] }),
            Corpus = GroupQueryCommand.ReadCorpus(cache, out _).Select(word => new { word.Form, word.Tokens })
                .OrderBy(word => word.Form, StringComparer.Ordinal),
            Progress = ProgressProjectionBuilder.Aggregate(ProgressProjectionBuilder.Build(projection).Texts).Tokens.Total,
        });
    }

    private static IReadOnlyList<string> Compose(LcmCache cache, SelectionRequest request)
    {
        var project = new ProjectLocator(cache.ProjectId.Path, cache.ProjectId.Name);
        using var database = MotifDatabase.OpenOwned(
            Path.Combine(Path.GetDirectoryName(cache.ProjectId.Path)!, Guid.NewGuid().ToString("N") + ".motif.db"),
            project, MotifSchema.CurrentSchema, new Version(1, 0));
        var composed = SelectionComposer.Compose(cache, request, new AssessmentRepository(database));
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        return composed.Value!.Selection.Words;
    }

    // A Text of one paragraph, using the project's wordform where it has one, as a parsed paragraph does.
    internal static IText AddText(LcmCache cache, params string[] words) => AddText(cache, Guid.NewGuid(), words);

    private static IText AddText(LcmCache cache, Guid id, params string[] words)
    {
        var services = cache.ServiceLocator;
        IText text = null!;
        Do(cache, () =>
        {
            text = services.GetInstance<ITextFactory>().Create(id);
            text.Name.set_String(cache.DefaultAnalWs, "added");
            text.ContentsOA = services.GetInstance<IStTextFactory>().Create();
            var paragraph = services.GetInstance<IStTxtParaFactory>().Create();
            text.ContentsOA.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(string.Join(' ', words), cache.DefaultVernWs);
            if (paragraph.SegmentsOS.Count == 0)
                paragraph.SegmentsOS.Add(services.GetInstance<ISegmentFactory>().Create());
            foreach (var word in words)
                paragraph.SegmentsOS[0].AnalysesRS.Add(services.GetInstance<IWfiWordformRepository>().AllInstances()
                    .FirstOrDefault(known => known.Form.VernacularDefaultWritingSystem?.Text == word) ?? Wordform(cache, word));
        });
        return text;
    }

    private static IWfiWordform Wordform(LcmCache cache, string form) =>
        cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(form, cache.DefaultVernWs));

    internal static ICmPossibility Genre(LcmCache cache, Guid id, string name)
    {
        var services = cache.ServiceLocator;
        cache.LangProject.GenreListOA ??= services.GetInstance<ICmPossibilityListFactory>().Create();
        var genre = services.GetInstance<ICmPossibilityFactory>().Create(id, cache.LangProject.GenreListOA);
        genre.Name.set_String(cache.DefaultAnalWs, name);
        return genre;
    }

    internal static void Do(LcmCache cache, Action action) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => action());
}
