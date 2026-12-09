using SIL.Motif.App.Views.Guide;
using Avalonia.Headless;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.App.Compare;
using SIL.Motif.App.Preview;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Sources;
using SIL.TextEditing;
using SIL.TextEditing.Avalonia;
using Xunit;

namespace SIL.Motif.Tests.App.RealClient;

/// <summary>
/// A Discussion edited as FieldWorks Markdown (SIL.TextEditing ADR 0035) in a project built at run time from
/// <see cref="SeededGdrs"/> (ADR 0002): the window, the real stores and commands, and LibLCM in place of FieldWorks.
/// </summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheTestCollection.Name)]
public sealed class SourceModeRealProjectTests(PristineProjectFixture pristine)
{
    [Fact]
    public void SourceIndexingCanReadTheProjectWhileTheRunnerHasACaptureFileOpen()
    {
        var path = ProjectWithGdrs();
        var capture = Path.Combine(RootFor(path), "captures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(capture);
        using var stagingFile = new FileStream(Path.Combine(capture, Path.GetFileName(path)),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var database = ProjectMotifDatabase.Open(path);

        var indexed = SourceIndexRefresh.Run(database);

        Assert.True(indexed.Status == JobStatus.Completed, indexed.ResultJson);
    }

    [Fact]
    public void ReopeningAndUndoingAPendingTitleRestoresItsPreviousDraftValue()
    {
        var path = ProjectWithGdrs();
        var root = RootFor(path);
        var shown = Show(path, "GDR-1");
        AvaloniaHeadlessFixture.RunUntilComplete(async () =>
        {
            await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
            var store = new GdrEditStore(path, root, runner);
            var window = new GuideEditorWindow([shown.Record], id => Show(path, id), store,
                () => Task.FromResult(true), projectName: Path.GetFileNameWithoutExtension(path));
            using var closer = window.CloseOnExit();
            window.Show();
            window.Show(shown.Record.Id);
            await window.Loading;
            Assert.True(await window.OpenMarkdownAsync(), window.StatusText);
            window.MarkdownText = window.MarkdownText.Replace("title-1", "first title", StringComparison.Ordinal);
            Assert.True(await window.SaveMarkdownAsync(), window.StatusText);
            await window.Loading;
            Assert.True(await window.OpenMarkdownAsync(), window.StatusText);
            Assert.Contains("first title", window.MarkdownText, StringComparison.Ordinal);
            window.MarkdownText = window.MarkdownText.Replace("first title", "second title", StringComparison.Ordinal);
            Assert.True(await window.SaveMarkdownAsync(), window.StatusText);
            await window.Loading;
            Assert.True(await window.UndoMarkdownAsync(), window.StatusText);
            await window.Loading;
            Assert.True(await window.ApplyAsync(), window.StatusText);
        }, TimeSpan.FromMinutes(4));
        Assert.Equal("first title", Show(path, "GDR-1").Record.Title);
    }

    [Fact]
    public void ReopeningAPendingDescriptionPreservesLinkPropertiesWhenSavedAndApplied()
    {
        var path = ProjectWithGdrs();
        var root = RootFor(path);
        var shown = Show(path, "GDR-1");
        var before = shown.DescriptionAlternatives.Single(item => item.WritingSystem == "en");
        var properties = new TextProps(new Dictionary<int, (int, int)> { [TextPropertyNumbers.Underline] = (0, 3) },
            new Dictionary<int, string>());
        var initial = new TextRichStringPayload("CmPossibility.Description", "en",
            [new TextRun("link", "en", "Emphasis", properties, SeededGdrs.HyperlinkData)], new(before.Text, before.Digest));

        AvaloniaHeadlessFixture.RunUntilComplete(async () =>
        {
            await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
            var store = new GdrEditStore(path, root, runner);
            var staged = await store.StageMarkdownAsync(new GdrMarkdownEdits(shown.Record.Id, [initial], null));
            Assert.Null(staged.Refusal);
            var window = new GuideEditorWindow([shown.Record], id => Show(path, id), store,
                () => Task.FromResult(true), projectName: Path.GetFileNameWithoutExtension(path));
            using var closer = window.CloseOnExit();
            window.Show();
            window.Show(shown.Record.Id);
            await window.Loading;
            Assert.True(await window.OpenMarkdownAsync(), window.StatusText);
            window.MarkdownText = window.MarkdownText.Replace("[link]", "[linked]", StringComparison.Ordinal);
            Assert.True(await window.SaveMarkdownAsync(), window.StatusText);
            var pending = ProposalCommands.PendingTextRichString(new TextRichStringFieldRequest(path, shown.Record.Id,
                "CmPossibility.Description", "en"));
            Assert.True(pending.Succeeded, pending.Refusal?.Message);
            Assert.Equal((0, 3), Assert.Single(pending.Value!.RichString!.Runs).Props!.Ints[TextPropertyNumbers.Underline]);
            await window.Loading;
            Assert.True(await window.ApplyAsync(), window.StatusText);
        }, TimeSpan.FromMinutes(4));

        var run = Assert.Single(Show(path, "GDR-1").DescriptionAlternatives.Single(item => item.WritingSystem == "en").Runs);
        Assert.Equal("linked", run.Text);
        Assert.Equal("en", run.WritingSystem);
        Assert.Equal("Emphasis", run.Style);
        Assert.Equal(SeededGdrs.HyperlinkData, run.ObjData);
        // LibLCM writes underline with its enum variation; the pending assertion checks the authored variation.
        Assert.Equal(new GdrIntProperty(3, 3), run.Properties.Ints[TextPropertyNumbers.Underline]);
        Assert.Single(run.Properties.Ints);
        Assert.Equal("Emphasis", Assert.Single(run.Properties.Strings).Value);
    }

    [Fact]
    public void ADiscussionEditedAsMarkdownStagesAppliesAndReadsBackWithItsFormattingAndLinks()
    {
        var path = ProjectWithGdrs();
        var root = RootFor(path);
        var record = Show(path, "GDR-1");
        var id = record.Record.Id;
        var starting = Text(record.Discussion[0]);
        string? markdown = null;

        AvaloniaHeadlessFixture.RunUntilComplete(async () =>
        {
            await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
            var window = new GuideEditorWindow([record.Record], shown => GdrQuery.ShowWhole(new GdrShowRequest(path, shown)).Value,
                new GdrEditStore(path, root, runner), () => Task.FromResult(true), projectName: Path.GetFileNameWithoutExtension(path));
            using var closer = window.CloseOnExit();
            window.Show();
            window.Show(id);
            await window.Loading;
            var field = window.Field!;
            field.Focus();

            // There and back with nothing changed is no edit.
            Assert.True(window.ToggleSourceMode());
            Assert.True(field.IsSourceMode);
            Assert.Equal("Editing as Markdown", window.StatusText);
            markdown = field.SourceView!.Editor.Document.PlainText();
            Assert.True(window.ToggleSourceMode(), markdown);
            Assert.False(field.IsSourceMode);
            Assert.Equal("Back to rich text", window.StatusText);
            Assert.Null(window.Session!.Pending);

            // Ctrl+Shift+M in the field, a bold word typed as Markdown, and the bar's button back.
            field.Focus();
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.M, Avalonia.Input.RawInputModifiers.Control | Avalonia.Input.RawInputModifiers.Shift);
            Assert.True(field.IsSourceMode);
            var view = field.SourceView!;
            view.Editor.SetCaret(new TextPosition(0, 0));
            window.KeyTextInput("**b** zz ");
            Assert.True(window.ToggleSourceMode(), view.Editor.Document.PlainText());
            Assert.NotNull(window.Session!.Pending);
            await Staged(path, id);
            for (var i = 0; i < 20; i++) await Task.Delay(25);
            Assert.Equal("Back to rich text", window.StatusText);
            Assert.True(await window.ApplyAsync(), window.StatusText);
        }, TimeSpan.FromMinutes(4));

        var applied = Show(path, "GDR-1").Discussion;
        Assert.Equal("b zz " + starting, Text(applied[0]));
        var bold = applied[0].Runs.Single(run => run.Text == "b");
        Assert.Equal(1, bold.Properties.Ints[TextPropertyNumbers.Bold].Value);
        Assert.Equal("Emphasis", applied[0].Runs.Single(run => run.Text == "y").Style);
        Assert.Equal(SeededGdrs.HyperlinkData, applied[0].Runs.Single(run => run.Text == "link").ObjData);
        Assert.Equal(SeededGdrs.ObjectData, applied[0].Runs.Single(run => run.Text == "￼").ObjData);
        Assert.Equal(record.Discussion[1].Key, applied[1].Key);
        Assert.True(applied[1].RightToLeft);
        Assert.Contains("https://example.invalid/x", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownWithAnErrorStaysInSourceModeAndAStaleDiscussionGoesBackToRichTextBeforeCompare()
    {
        var path = ProjectWithGdrs();
        var root = RootFor(path);
        var record = Show(path, "GDR-1");
        var id = record.Record.Id;
        var starting = Text(record.Discussion[0]);

        AvaloniaHeadlessFixture.RunUntilComplete(async () =>
        {
            await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
            var compared = new List<CompareWindow>();
            var window = new GuideEditorWindow([record.Record], shown => GdrQuery.ShowWhole(new GdrShowRequest(path, shown)).Value,
                new GdrEditStore(path, root, runner), () => Task.FromResult(true), projectName: Path.GetFileNameWithoutExtension(path),
                compare: compare =>
                {
                    compared.Add(compare);
                    Assert.True(compare.Finish());
                    return Task.FromResult(compare.Outcome);
                });
            using var closer = window.CloseOnExit();
            window.Show();
            window.Show(id);
            await window.Loading;
            var field = window.Field!;
            field.Focus();
            window.KeyTextInput("zz ");
            window.Session!.EndSession();
            await Staged(path, id);

            InFieldWorks(path, "GDR-1", (cache, text) =>
            {
                var first = (IStTxtPara)text.ParagraphsOS[0];
                var contents = first.Contents.GetBldr();
                contents.Replace(contents.Length, contents.Length, " fw", TsStringUtils.MakeProps(null, cache.DefaultAnalWs));
                first.Contents = contents.GetString();
            });
            Assert.False(await window.ApplyAsync());
            Assert.False(await window.ApplyAsync());
            Assert.True(window.IsStaleStripShown);

            // An error keeps the field in Markdown, and Compare and Apply wait until it is fixed or thrown away.
            Assert.True(window.ToggleSourceMode());
            var view = field.SourceView!;
            view.Editor.SetCaret(new TextPosition(0, 0));
            window.KeyTextInput("[t](/lexicon/nothing-here) ");
            Assert.False(window.ToggleSourceMode());
            Assert.True(field.IsSourceMode);
            Assert.False(await window.CompareAsync());
            Assert.Equal(GuideSectionEditor.MarkdownFixFirstMessage, window.StatusText);
            Assert.False(await window.ApplyAsync());
            Assert.Equal(GuideSectionEditor.MarkdownFixFirstMessage, window.StatusText);
            Assert.Empty(compared);
            Assert.True(field.IsSourceMode);

            // Fixed, Compare first goes back to rich text with the Markdown's edit, then compares.
            view.Editor.SetCaret(new TextPosition(0, 0));
            view.Editor.SetCaret(new TextPosition(0, "[t](/lexicon/nothing-here) ".Length), extend: true);
            window.KeyTextInput("mm ");
            Assert.True(await window.CompareAsync(), window.StatusText);
            Assert.False(field.IsSourceMode);
            await window.Loading;
            Assert.Single(compared);
            Assert.True(await window.ApplyAsync(), window.StatusText);
        }, TimeSpan.FromMinutes(4));

        Assert.Equal("mm zz " + starting + " fw", Text(Show(path, "GDR-1").Discussion[0]));
    }

    [Fact]
    public void ADefinitionInAWritingSystemThatIsNotFirstEditedAsMarkdownAppliesAndReadsBackInItsOwnWritingSystem()
    {
        var path = ProjectWithGdrs(SeedDefinition);
        var root = RootFor(path);
        var senses = Senses(path);
        Assert.NotEqual("en", senses.WritingSystems[0].Tag);
        var senseId = senses.Senses.Single(sense => sense.Label.StartsWith(DefinedForm, StringComparison.Ordinal)).Id;

        AvaloniaHeadlessFixture.RunUntilComplete(async () =>
        {
            await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(root));
            var window = new SenseDefinitionPreviewWindow(senses, () => Senses(path), new SenseDefinitionStore(path, root, runner));
            using var closer = window.CloseOnExit();
            window.Show();
            window.Show(senseId);
            await window.Loading;
            var english = window.FieldFor("en")!;
            english.Focus();

            Assert.True(window.ToggleSourceMode("en"));
            english.SourceView!.Editor.SetCaret(new TextPosition(0, 0));
            window.KeyTextInput("**b** ");
            Assert.True(window.ToggleSourceMode("en"), english.SourceView?.Editor.Document.PlainText());
            var request = new TextRichStringFieldRequest(path, senseId, SenseDefinitionStore.Field, "en");
            for (var waited = 0; waited < 200 && ProposalCommands.PendingTextRichString(request) is not { Succeeded: true, Value.RichString: not null }; waited++)
                await Task.Delay(50);
            Assert.True(await window.ApplyAsync(), window.StatusText);
        }, TimeSpan.FromMinutes(4));

        var runs = Senses(path).Senses.Single(sense => sense.Id == senseId).Definition.Single(alternative => alternative.WritingSystem == "en").Runs;
        Assert.Equal("b x y link", string.Concat(runs.Select(run => run.Text)));
        Assert.All(runs, run => Assert.Equal("en", run.WritingSystem));
        Assert.Equal(1, runs.Single(run => run.Text == "b").Properties.Ints[TextPropertyNumbers.Bold].Value);
        Assert.Equal("Emphasis", runs.Single(run => run.Text == "y").Style);
        Assert.Equal(SeededGdrs.HyperlinkData, runs.Single(run => run.Text == "link").ObjData);
    }

    private const string DefinedForm = "defined-1";

    // A sense whose English Definition has plain text, a character style and a link.
    private static void SeedDefinition(LcmCache cache) => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
    {
        var services = cache.ServiceLocator;
        var entry = services.GetInstance<ILexEntryFactory>().Create();
        var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.LexemeFormOA = form;
        form.Form.set_String(cache.DefaultVernWs, DefinedForm);
        var sense = services.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.Gloss.set_String(cache.DefaultAnalWs, "gloss-1");
        var english = services.WritingSystemManager.Get("en").Handle;
        var definition = TsStringUtils.MakeStrBldr();
        definition.Replace(0, 0, "x ", TsStringUtils.MakeProps(null, english));
        var styled = TsStringUtils.MakePropsBldr();
        styled.SetIntPropValues((int)FwTextPropType.ktptWs, 0, english);
        styled.SetStrPropValue((int)FwTextPropType.ktptNamedStyle, "Emphasis");
        definition.Replace(definition.Length, definition.Length, "y", styled.GetTextProps());
        definition.Replace(definition.Length, definition.Length, " ", TsStringUtils.MakeProps(null, english));
        var link = TsStringUtils.MakePropsBldr();
        link.SetIntPropValues((int)FwTextPropType.ktptWs, 0, english);
        link.SetStrPropValue((int)FwTextPropType.ktptObjData, SeededGdrs.HyperlinkData);
        definition.Replace(definition.Length, definition.Length, "link", link.GetTextProps());
        sense.Definition.set_String(english, definition.GetString());
    });

    private static SenseDefinitionsResponse Senses(string path)
    {
        var read = RichStringQuery.SenseDefinitions(path);
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return read.Value!;
    }

    // The window stages on a thread of its own, so the test waits until the Draft holds the edit.
    private static async Task Staged(string path, string id)
    {
        var request = new TextParagraphsFieldRequest(path, id, GdrDiscussionPayload.Field);
        for (var waited = 0; waited < 200; waited++)
        {
            if (ProposalCommands.PendingTextParagraphs(request) is { Succeeded: true, Value.Paragraphs: not null }) return;
            await Task.Delay(50);
        }
        Assert.Fail("The edit never reached the pending changes.");
    }

    private static void InFieldWorks(string path, string abbreviation, Action<LcmCache, IStText> change)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCache(path);
        var record = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(possibility => possibility.Abbreviation.AnalysisDefaultWritingSystem.Text == abbreviation);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => change(cache, record.DiscussionOA));
        new FwDataProjectLoader().Save(cache);
    }

    private static string Text(GdrParagraph paragraph) => string.Concat(paragraph.Runs.Select(run => run.Text));

    private static GdrShowResponse Show(string path, string id)
    {
        var shown = GdrQuery.ShowWhole(new GdrShowRequest(path, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return shown.Value!;
    }

    private string ProjectWithGdrs(Action<LcmCache>? more = null)
    {
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            more?.Invoke(cache);
            path = cache.ProjectId.Path;
            new FwDataProjectLoader().Save(cache);
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    private static string RootFor(string projectPath)
    {
        // Keep in-flight runner staging files outside the tree copied for Source indexing.
        var scratch = Directory.GetParent(Path.GetDirectoryName(projectPath)!)!;
        var root = Path.Combine(scratch.FullName, "source-mode-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
