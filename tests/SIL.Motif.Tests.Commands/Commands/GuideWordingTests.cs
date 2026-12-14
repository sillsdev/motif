using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The Guide wording check: the rules, the allowlist seam, the write-time refusal and the scan.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class GuideWordingTests(PristineProjectFixture pristine)
{
    public static TheoryData<string, string, string> Samples => new()
    {
        { "avoided-gdr", "The GDR number says so.", "GDR" },
        { "avoided-gdr", "Both GDRs agree.", "GDRs" },
        { "avoided-gdr", "The Grammar Design Record says so.", "Grammar Design Record" },
        { "avoided-guide-format", "Paste the GDR Markdown here.", "GDR Markdown" },
        { "avoided-guide-check", "Run the Guide validation first.", "Guide validation" },
        { "rig-gate", "The gate refused the slot.", "gate" },
        { "rig-lane", "Each lane keeps its own list.", "lane" },
        { "rig-trial", "The Trial showed no change.", "Trial" },
        { "rig-gold", "Gold analyses fit the stem.", "Gold" },
        { "rig-pinned", "The stem stays pinned.", "pinned" },
        { "commit-sha", "Changed in 3f9a1c7e2b.", "3f9a1c7e2b" },
        { "undefined-short-id", "b7 does the g124 here.", "b7" },
    };

    [Theory]
    [MemberData(nameof(Samples))]
    public void EveryRuleFiresOnItsSample(string rule, string sample, string matched)
    {
        var hits = GuideWording.Scan(sample);

        var hit = Assert.Single(hits, item => item.RuleId == rule && item.Text == matched);
        Assert.False(string.IsNullOrWhiteSpace(hit.Reason));
        Assert.False(string.IsNullOrWhiteSpace(hit.Instead));
    }

    [Fact]
    public void EveryShippedRuleHasASampleAndTheFourFields()
    {
        Assert.All(GuideWording.Rules, rule =>
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Id));
            Assert.False(string.IsNullOrWhiteSpace(rule.Regex));
            Assert.False(string.IsNullOrWhiteSpace(rule.Reason));
            Assert.False(string.IsNullOrWhiteSpace(rule.Instead));
        });
        Assert.Equal(GuideWording.Rules.Select(rule => rule.Id).Order(), Samples.Select(row => (string)row[0]).Distinct().Order());
    }

    [Fact]
    public void ASectionIdPassesButTheBareTermDoesNot()
    {
        Assert.Empty(GuideWording.Scan("See GDR-48 and GDR-8 for the plural."));
        Assert.Equal("GDR", Assert.Single(GuideWording.Scan("The GDR says so, see GDR-48.")).Text);
    }

    [Fact]
    public void HexLookingWordsPassAndAShaWithDigitsAndLettersDoesNot()
    {
        Assert.Empty(GuideWording.Scan("The deface, faced, beaded and effaced forms, and GDR-1234567."));
        Assert.Equal("3f9a1c7e2b", Assert.Single(GuideWording.Scan("Fixed in 3f9a1c7e2b.")).Text);
        Assert.Empty(GuideWording.Scan("The number 1234567 is not a hash."));
    }

    [Fact]
    public void ADefinedGlossaryIdPasses()
    {
        var text = "c11 marks the plural.";

        Assert.Equal("c11", Assert.Single(GuideWording.Scan(text)).Text);
        Assert.Empty(GuideWording.Scan(text, ["c11"]));
        Assert.Empty(GuideWording.Scan(text, ["C11"]));
    }

    [Fact]
    public void TheGlossarySeamIsEmptyUntilTheGuideDefinesOne() => Assert.Empty(GuideWording.GlossaryAllowlist("any.fwdata"));

    [Fact]
    public void AParagraphInFieldWorksTermsPasses()
    {
        var text = "Plural nouns take the suffix -ma after a vowel-final stem (see 4.2). The affix slot follows the inflection class; " +
            "the defaced word 1234567 and the gloss 1SG stay unflagged. Gated communities and golden rules are ordinary words.";

        Assert.Empty(GuideWording.Scan(text));
    }

    [Fact]
    public void CodeLinkTargetsAndFrontMatterAreNotRead()
    {
        var text = "---\nfwmd: 1\ngate: x\n---\nUse `c11` and [the stem](fw:Lexicon/3f9a1c7e2b) or https://example.org/b7.\n" +
            "```motif-query\nid: g124\nrun: motif query words --where gate\n```\nDone.";

        Assert.Empty(GuideWording.Scan(text));
    }

    [Fact]
    public void LinesPointAtTheOriginalText()
    {
        var hit = Assert.Single(GuideWording.Scan("One.\n```text\ngate\n```\nThe lane."));

        Assert.Equal((5, "lane"), (hit.Line, hit.Text));
    }

    [Fact]
    public void AnEditIsJudgedOnWhatItAdds()
    {
        var added = GuideWording.Added("The gate and the lane and the gate.", "The gate stays.");

        Assert.Equal(["lane", "gate"], added.Select(hit => hit.Text));
    }

    [Fact]
    public void TheRefusalListsEveryHitWithItsFacts()
    {
        var refusal = GuideWordingRefusal.For(GuideWording.Scan("The GDR and the gate, then c11 and the gate again."))!;

        Assert.Equal(RefusalCodes.GuideWording, refusal.Code);
        Assert.Equal("3", refusal.Facts["distinctHits"]);
        Assert.Equal("4", refusal.Facts["hitCount"]);
        var texts = Enumerable.Range(1, 3).Select(i => refusal.Facts[$"hit{i}.text"]).ToArray();
        Assert.Equal(["GDR", "gate", "c11"], texts);
        Assert.Equal("avoided-gdr", refusal.Facts["hit1.rule"]);
        Assert.Equal("Grammar Guide section", refusal.Facts["hit1.instead"]);
        Assert.Equal("2", refusal.Facts["hit2.count"]);
        Assert.False(string.IsNullOrWhiteSpace(refusal.Facts["hit1.reason"]));
        Assert.Contains("c11", refusal.Message, StringComparison.Ordinal);
        Assert.Null(GuideWordingRefusal.For([]));
    }

    [Fact]
    public void AddEditAndDecideRefuseBadWordingAndStageNothing()
    {
        var path = ProjectWithGdrs();

        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Plural by the gate", Markdown: "### How it works\n\nThe lane uses the GDR."));
        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", "### How it works\n\nPinned by q32 and the gate."));
        var decided = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-2", "the gate", "the lane", "it was pinned"));
        var batch = GdrEditCommands.DecideBatch(new GdrDecideBatchRequest(path, [new GdrDecisionRow(3, "GDR-2", "a", "b", "the gate"), new GdrDecisionRow(7, "GDR-2", "c", "d", "q32")], null));

        Assert.All(new[] { added.Refusal, edited.Refusal, decided.Refusal, batch.Refusal }, refusal => Assert.Equal(RefusalCodes.GuideWording, refusal?.Code));
        Assert.Equal(["GDR", "gate", "lane"], Enumerable.Range(1, 3).Select(i => added.Refusal!.Facts[$"hit{i}.text"]).Order(StringComparer.Ordinal));
        Assert.Contains("q32", edited.Refusal!.Facts.Values);
        Assert.Equal("3", batch.Refusal!.Facts["hit1.line"]);
        Assert.Equal("7", batch.Refusal.Facts["hit2.line"]);
        Assert.Equal("", Pending(path));
    }

    [Fact]
    public void AnEditThatLeavesOlderWordingAloneIsNotRefused()
    {
        var path = ProjectWithGdrs(cache => SeedLines(cache, "GDR-2", "The old gate stays."));
        var markdown = new GdrMarkdownView(GdrQuery.ShowWhole(new GdrShowRequest(path, "GDR-2")).Value!, Path.GetFileNameWithoutExtension(path)).Text;

        var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown.Replace("stays.", "stays here.", StringComparison.Ordinal)));

        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        Assert.Equal(RefusalCodes.GuideWording, GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-2", markdown.Replace("stays.", "stays at the gate.", StringComparison.Ordinal))).Refusal?.Code);
    }

    [Fact]
    public void CleanTextIsStaged()
    {
        var path = ProjectWithGdrs();

        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Plural nouns", Markdown: "### How it works\n\nThe suffix -ma follows a vowel-final stem."));

        Assert.True(added.Succeeded, added.Refusal?.Message);
    }

    [Fact]
    public void ScanReportsEveryHitOfTheGuideWithoutRefusing()
    {
        var path = ProjectWithGdrs(cache => SeedLines(cache, "GDR-2", "The gate refused it.", "See c11 and the gate."));

        var scan = GdrQuery.Check(new GdrCheckRequest(path, Wording: true));

        Assert.True(scan.Succeeded, scan.Refusal?.Message);
        var wording = scan.Value!.Wording!;
        Assert.Equal(GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records.Count, wording.Scanned);
        Assert.Equal(["c11", "gate"], wording.Hits.Select(hit => hit.Text).Order(StringComparer.Ordinal));
        Assert.All(wording.Hits, hit => Assert.Equal("GDR-2", hit.Section));
        Assert.Equal(2, wording.Hits.Single(hit => hit.Text == "gate").Count);
        Assert.True(scan.Value.InSync);
        var allowed = GdrQuery.Check(new GdrCheckRequest(path, Wording: true, Allow: ["c11"])).Value!.Wording!;
        Assert.Equal(["gate"], allowed.Hits.Select(hit => hit.Text));
    }

    [Fact]
    public void ScanReadsAMarkdownFileAndRefusesAMissingOne()
    {
        var path = ProjectWithGdrs();
        var file = Path.Combine(Path.GetTempPath(), "wording-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(file, "# Title\n\nThe lane and 3f9a1c7e2b.\n");
        try
        {
            var wording = GdrQuery.Check(new GdrCheckRequest(path, Wording: true, File: file)).Value!.Wording!;

            Assert.Equal(1, wording.Scanned);
            Assert.Equal(["lane", "3f9a1c7e2b"], wording.Hits.Select(hit => hit.Text));
            Assert.All(wording.Hits, hit => Assert.Equal(3, hit.Line));
        }
        finally { File.Delete(file); }
        Assert.Equal(RefusalCodes.GrammarReadInvalidRequest, GdrQuery.Check(new GdrCheckRequest(path, Wording: true, File: file)).Refusal?.Code);
        Assert.Equal(RefusalCodes.GrammarReadInvalidRequest, GdrQuery.Check(new GdrCheckRequest(path, File: file)).Refusal?.Code);
    }

    [Fact]
    public void ScanReportsACleanGuideAsClean()
    {
        var path = ProjectWithGdrs();

        var wording = GdrQuery.Check(new GdrCheckRequest(path, Wording: true)).Value!.Wording!;

        Assert.Equal(0, wording.HitCount);
    }

    private static string Pending(string path) => ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
        (database, _) => CommandOutcome<string>.Success(new ProposalRepository(database).FindPendingChangesDraft()?.ProposalJson ?? "")).Value!;

    private static void SeedLines(LcmCache cache, string abbreviation, params string[] lines) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var record = SeededGdrs.Records(cache).PossibilitiesOS.Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == abbreviation);
            record.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            foreach (var text in lines)
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                record.DiscussionOA.ParagraphsOS.Add(paragraph);
                var builder = TsStringUtils.MakeStrBldr();
                var props = TsStringUtils.MakePropsBldr();
                props.SetIntPropValues((int)FwTextPropType.ktptWs, 0, cache.DefaultAnalWs);
                builder.Replace(0, 0, text, props.GetTextProps());
                paragraph.Contents = builder.GetString();
            }
        });

    private string ProjectWithGdrs(Action<LcmCache>? alsoSeed = null)
    {
        using var cache = pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var name in new[] { "Heading 3", "Bulleted List" })
            {
                if (cache.LangProject.StylesOC.Any(style => style.Name == name)) continue;
                var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                cache.LangProject.StylesOC.Add(style);
                style.Name = name;
                style.Type = StyleType.kstParagraph;
            }
        });
        SeededGdrs.Seed(cache);
        alsoSeed?.Invoke(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), Root(path)).Succeeded);
        return path;
    }

    private static string Root(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "wording-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
