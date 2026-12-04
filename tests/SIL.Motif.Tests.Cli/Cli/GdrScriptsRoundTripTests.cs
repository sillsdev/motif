using System.Diagnostics;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.RichText;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Complex-script and right-to-left Grammar Guide text through the real path a grammar lead takes:
/// <c>guide show --format fw-md</c>, edit the file, <c>guide edit --from-file</c>, dry run and apply, then show again.
/// The runs are read back from LibLCM, not from Motif's own view.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GdrScriptsRoundTripTests(PristineProjectFixture pristine) : GdrScriptsRoundTripBase(pristine)
{
    [Fact]
    public async Task AnNfdFileIsHeldDecomposedAndShownComposed()
    {
        var path = Project();
        // Two-part Tamil vowel signs are the letters whose NFC and NFD forms differ.
        var nfc = "கொ கோ கௌ".Normalize(NormalizationForm.FormC);
        var nfd = nfc.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(nfc, nfd);
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), nfd, nfd);

        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        var held = FromLcm(path, "GDR-2");
        Same(nfd, held.Title);
        Same(nfd, held.Paragraphs.Single().Single().Split('|')[0]);
        Same(C(markdown), await ShowAsync(path, "GDR-2"));
    }

    [Fact]
    public async Task ARightToLeftParagraphKeepsItsDirectionAndAMixedRunKeepsItsOrderAndWritingSystems()
    {
        var path = Project();
        Assert.Contains("rightToLeft=1", await ShowAsync(path, "GDR-1"), StringComparison.Ordinal);
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), "title-2",
            "::: {rightToLeft=1}\n[مرحبا بالعالم]{ws=ar}\n:::\n\nEnglish [كتاب]{ws=ar} then [புத்தகம்]{ws=ta} and ASCII.");

        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        Same(C(markdown), await ShowAsync(path, "GDR-2"));
        var held = FromLcm(path, "GDR-2").Paragraphs;
        Assert.Equal(["مرحبا بالعالم|ar"], held[0]);
        Assert.Equal(["English |en", "كتاب|ar", " then |en", D("புத்தகம்") + "|ta", " and ASCII.|en"], held[1]);
        using var cache = new FwDataProjectLoader().LoadScratchCache(path);
        var record = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.AnalysisDefaultWritingSystem.Text == "GDR-2");
        var paragraphs = record.DiscussionOA.ParagraphsOS.Cast<IStTxtPara>().ToArray();
        Assert.Equal(1, paragraphs[0].StyleRules.GetIntPropValues((int)FwTextPropType.ktptRightToLeft, out _));
        Assert.NotEqual(1, paragraphs[1].StyleRules?.GetIntPropValues((int)FwTextPropType.ktptRightToLeft, out _) ?? -1);
    }
}

/// <summary>More of the Grammar Guide script round trips, split from <see cref="GdrScriptsRoundTripTests"/> so they run beside it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrScriptsRoundTripPart2Tests(PristineProjectFixture pristine) : GdrScriptsRoundTripBase(pristine)
{
    [Fact]
    public async Task ATableOfTamilCellsKeepsTheTableStylesAndEveryCell()
    {
        var path = Project();
        var table = "| Form | Gloss |\n|---|---|\n| [புத்தகம்]{ws=ta} | kitabu |\n| [வினைச்சொல்]{ws=ta} | kitenzi |";
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), "title-2", table);

        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        var held = FromLcm(path, "GDR-2");
        Assert.Equal(["Table Header", "Table Row", "Table Row"], held.Styles);
        Assert.Contains(D("புத்தகம்") + "|ta", held.Paragraphs[1]);
        Assert.Contains(D("வினைச்சொல்") + "|ta", held.Paragraphs[2]);
        Same(C(markdown), await ShowAsync(path, "GDR-2"));
    }

    [Fact]
    public async Task SwahiliProseWithATamilExampleInOneSectionRoundTripsAndGuideCheckHasNoFalseFindings()
    {
        var path = Project();
        var prose = "Kitenzi cha Kiswahili huchukua viambishi: *ni-na-soma*. Mfano wa Kitamil: [வினைச்சொல்]{ws=ta} (\"verb\").";
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), "title-2", prose + "\n\n" + Body);
        var before = await CliProcess.RunAsync(_root, null, true, "guide", "check", "--project", path, "--json", "--autonomous");

        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        Same(C(markdown), await ShowAsync(path, "GDR-2"));
        var check = await CliProcess.RunAsync(_root, null, true, "guide", "check", "--project", path, "--json", "--autonomous");
        Assert.True(check.ExitCode == 0, check.Error + check.Output);
        Assert.DoesNotContain("fwmd.", check.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("fwmd.", before.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuideCheckExitsSevenWhenAQueryBlocksCountIsOutsideItsExpectAndZeroWhenItIsInside()
    {
        var failing = await CliProcess.RunAsync(_root, null, true, "guide", "check", "--project", ProjectWithQueryBlock(">=1000000"), "--json", "--autonomous");
        Assert.True(failing.ExitCode == 7, failing.FailureDetails);
        Assert.Contains("guide.query-count-mismatch", failing.Output, StringComparison.Ordinal);
        var passing = await CliProcess.RunAsync(_root, null, true, "guide", "check", "--project", ProjectWithQueryBlock(">=0"), "--json", "--autonomous");
        Assert.True(passing.ExitCode == 0, passing.FailureDetails);
        Assert.DoesNotContain("guide.query-count-mismatch", passing.Output, StringComparison.Ordinal);
    }
}

/// <summary>More of the Grammar Guide script round trips, split from <see cref="GdrScriptsRoundTripTests"/> so they run beside it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class GdrScriptsRoundTripPart3Tests(PristineProjectFixture pristine) : GdrScriptsRoundTripBase(pristine)
{
    [Fact]
    public async Task ATamilTitleAndBodyWithVowelSignsAndViramaRoundTripThroughShowEditApplyAndShow()
    {
        var path = Project();
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), TamilTitle, Body);

        var staged = await EditAsync(path, "GDR-2", markdown);
        Assert.Contains("title", staged.Fields);
        Assert.Contains("discussion", staged.Fields);
        Apply(path);

        // FieldWorks stores text decomposed, so it comes back as the NFD of what was written.
        Same(C(markdown), await ShowAsync(path, "GDR-2"));
        var held = FromLcm(path, "GDR-2");
        Same(D(TamilTitle), held.Title);
        foreach (var conjunct in Conjuncts.Split(' '))
            Assert.Contains(D(conjunct) + "|ta", held.Paragraphs.SelectMany(p => p));
    }

    [Fact]
    public async Task EditingTheSameFileAgainAfterApplyStagesNothingEvenThoughFieldWorksStoredItDecomposed()
    {
        var path = Project();
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), TamilTitle, Body);
        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        var again = await EditAsync(path, "GDR-2", markdown);

        Assert.Empty(again.Fields);
        Assert.Equal(0, again.OperationCount);
    }

    [Fact]
    public async Task InlineVernacularAndExplicitWsSpansKeepTheirWritingSystemInLibLcmAfterApply()
    {
        var path = Project();
        var markdown = WithContent(await ShowAsync(path, "GDR-2"), "title-2", Body);

        await EditAsync(path, "GDR-2", markdown);
        Apply(path);

        var runs = FromLcm(path, "GDR-2").Paragraphs.SelectMany(p => p).ToArray();
        Assert.Contains(D("க்ஷ") + "|ta", runs);
        Assert.Contains(D("ஸ்ரீ") + "|ta", runs);
        Assert.Contains(D("புத்தகம்") + "|ta", runs);
        Assert.Contains("مرحبا بالعالم|ar", runs);
        Assert.Contains("كتاب|ar", runs);
        // The {.v} span is the project's default vernacular writing system, not the analysis language.
        using var cache = new FwDataProjectLoader().LoadScratchCache(path);
        var defaultVernacular = cache.ServiceLocator.WritingSystemManager.Get(cache.DefaultVernWs).Id;
        Assert.Contains(D("வினைச்சொல்") + "|" + defaultVernacular, runs);
        Assert.DoesNotContain(runs, run => run.EndsWith("|en", StringComparison.Ordinal) && run.Contains('க'));
    }
}
