using SIL.Motif.Host;
using SIL.Motif.Host.Store;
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

/// <summary>What the split GdrScriptsRoundTripTests classes share; it holds no test.</summary>
public abstract class GdrScriptsRoundTripBase(PristineProjectFixture pristine) : IDisposable
{
    protected readonly string _root = MachineScope.UniqueScratch("motif-gdr-scripts-");

    protected const string TamilTitle = "வினைச்சொல் இணைப்பு";
    protected const string Conjuncts = "க்ஷ ஸ்ரீ";

    // The Discussion a lead writes: Tamil vernacular in Swahili and English prose.
    protected static readonly string Body = string.Join("\n\n",
        "### " + TamilTitle,
        "Kitenzi [வினைச்சொல்]{.v} na [க்ஷ]{ws=ta} pamoja na [ஸ்ரீ]{ws=ta}: the verb joins.",
        "[مرحبا بالعالم]{ws=ar}",
        "Mixed: the word [كتاب]{ws=ar} means book, like [புத்தகம்]{ws=ta}, in one run.",
        "| Form | Gloss |\n|---|---|\n| [புத்தகம்]{ws=ta} | kitabu |\n| [வினை]{ws=ta} | kitenzi |");

    protected static void SeedScripts(LcmCache cache)
    {
        SeededGdrs.Seed(cache);
        SeedScriptsWithoutGdrs(cache);
    }

    protected static void SeedScriptsWithoutGdrs(LcmCache cache)
    {
        SeededGdrs.SeedTableStyles(cache);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.ServiceLocator.WritingSystemManager.GetOrSet("ta", out var tamil);
            var systems = cache.ServiceLocator.WritingSystems;
            systems.VernacularWritingSystems.Add(tamil);
            systems.CurrentVernacularWritingSystems.Add(tamil);
            foreach (var name in new[] { "Heading 3", "Bulleted List" })
            {
                if (cache.LangProject.StylesOC.Any(style => style.Name == name)) continue;
                var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                cache.LangProject.StylesOC.Add(style);
                style.Name = name;
                style.Type = StyleType.kstParagraph;
            }
        });
    }

    protected static void AddQueryBlock(LcmCache cache, string expect)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var record = SeededGdrs.Records(cache).PossibilitiesOS
                .Single(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-2");
            record.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            foreach (var line in new[]
                     {
                         "```motif-query", "id: all", "title: All", "run: motif query forms",
                         "expect: " + expect, "```",
                     })
            {
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                record.DiscussionOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(line, cache.DefaultAnalWs);
            }
        });
    }

    protected string Project()
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeedScripts(cache);
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    // FieldWorks stores text decomposed (NFD), so what the project holds is the NFD of what went in.
    protected static string D(string text) => text.Normalize(NormalizationForm.FormD);

    // Motif shows text composed (NFC), as FieldWorks saves it, whichever form went in (ADR 0037).
    protected static string C(string text) => text.Normalize(NormalizationForm.FormC);

    protected static void Same(string expected, string actual) =>
        Assert.True(expected == actual, "expected " + System.Text.Json.JsonSerializer.Serialize(expected) +
            " but was " + System.Text.Json.JsonSerializer.Serialize(actual));

    protected async Task<string> ShowAsync(string path, string id, string? asOf = null) =>
        await ShowInAsync(_root, path, id, asOf);

    protected static async Task<string> ShowInAsync(string workerRoot, string path, string id, string? asOf = null)
    {
        var arguments = new List<string> { "guide", "show", "--project", path, id, "--format", "fw-md" };
        if (asOf is not null) arguments.AddRange(["--as-of", asOf]);
        var run = await CliInProcess.RunAsync(CliProcess.CreateStartInfo(workerRoot, null, true, arguments.ToArray()));
        Assert.True(run.ExitCode == 0, run.Error);
        return run.Output;
    }

    protected async Task<GdrEditResponse> EditAsync(string path, string id, string markdown) =>
        await EditInAsync(_root, path, id, markdown);

    protected static async Task<GdrEditResponse> EditInAsync(string workerRoot, string path, string id, string markdown)
    {
        Directory.CreateDirectory(workerRoot);
        var file = Path.Combine(workerRoot, "edit-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllBytes(file, new UTF8Encoding(false).GetBytes(markdown));
        var edit = await CliInProcess.RunAsync(workerRoot, null, true, "guide", "edit", "--project", path, id, "--from-file", file, "--json");
        Assert.True(edit.ExitCode == 0, edit.Error + edit.Output);
        return ProjectionJson.Deserialize<GdrEditResponse>(edit.Output)!;
    }

    // Replaces the title and the Discussion of the shown whole record.
    protected static string WithContent(string shown, string title, string body)
    {
        var text = shown.Replace("title-2", title, StringComparison.Ordinal);
        var start = text.IndexOf("::: {field=discussion}\n", StringComparison.Ordinal);
        Assert.True(start >= 0, text);
        return text[..start] + "::: {field=discussion}\n" + body + "\n:::\n";
    }

    protected void Apply(string path) => ApplyIn(_root, path);

    protected static void ApplyIn(string workerRoot, string path)
    {
        var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(workerRoot));
        try
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyPendingRequest(path, null, null, TestActors.Person),
                dryRunTimeout: TimeSpan.FromMinutes(2), runnerLauncher: runner);
            Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
            Assert.True(applied.Value!.Applied, applied.Value.Summary);
        }
        finally
        {
            runner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), workerRoot).Succeeded);
    }

    /// <summary>What LibLCM holds: the title, and each paragraph's runs as text|tag.</summary>
    protected static (string Title, string[][] Paragraphs, string[] Styles) FromLcm(string path, string abbreviation)
    {
        var (title, paragraphs, styles, _) = FromLcmWithDefaultVernacular(path, abbreviation);
        return (title, paragraphs, styles);
    }

    protected static (string Title, string[][] Paragraphs, string[] Styles, string DefaultVernacular)
        FromLcmWithDefaultVernacular(string path, string abbreviation)
    {
        using var cache = new FwDataProjectLoader().LoadPrivateCache(path);
        var record = cache.ServiceLocator.GetInstance<ICmPossibilityRepository>().AllInstances()
            .Single(item => item.Abbreviation.AnalysisDefaultWritingSystem.Text == abbreviation);
        var wsm = cache.ServiceLocator.WritingSystemManager;
        var title = record.Name.AnalysisDefaultWritingSystem.Text;
        var paragraphs = record.DiscussionOA.ParagraphsOS.Cast<IStTxtPara>().Select(paragraph =>
        {
            var contents = paragraph.Contents;
            return Enumerable.Range(0, contents.RunCount).Select(i =>
            {
                var run = contents.get_RunText(i);
                var ws = contents.get_Properties(i).GetIntPropValues((int)FwTextPropType.ktptWs, out _);
                return run + "|" + wsm.Get(ws).Id;
            }).ToArray();
        }).ToArray();
        var defaultVernacular = wsm.Get(cache.DefaultVernWs).Id;
        return (title, paragraphs, record.DiscussionOA.ParagraphsOS.Cast<IStTxtPara>().Select(p => p.StyleName).ToArray(),
            defaultVernacular);
    }

    protected string ProjectWithQueryBlock(string expect)
    {
        Directory.CreateDirectory(_root);
        string path;
        using (var cache = pristine.NewScratch())
        {
            SeededGdrs.Seed(cache);
            AddQueryBlock(cache, expect);
            new FwDataProjectLoader().SavePrivate(cache);
            path = cache.ProjectId.Path;
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    protected static void QuiesceAllDatabases(string root, HashSet<string>? collected = null)
    {
        if (!Directory.Exists(root)) return;
        foreach (var pattern in new[] { "*.motif.db", "motif.db" })
        {
            string[] paths;
            try { paths = Directory.GetFiles(root, pattern, SearchOption.AllDirectories); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var databasePath in paths)
            {
                collected?.Add(databasePath);
                try { StoreFiles.Quiesce(databasePath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    protected static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        QuiesceAllDatabases(_root);
        TryDeleteDirectory(_root);
    }
}
