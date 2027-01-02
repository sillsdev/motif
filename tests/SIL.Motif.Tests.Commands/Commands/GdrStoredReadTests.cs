using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class GdrStoredReadTests(
    PristineProjectFixture pristine,
    GdrStoredReadTests.SharedGdrStoredReadFixture shared)
    : IClassFixture<GdrStoredReadTests.SharedGdrStoredReadFixture>, IDisposable
{
    public sealed class SharedGdrStoredReadFixture : IDisposable
    {
        private SavedStates? _states;
        private string? _fwDataPath;

        internal string RestoreDefault(PristineProjectFixture pristine)
        {
            if (_states is null)
            {
                using (var scratch = pristine.NewScratch())
                {
                    SeededGdrs.Seed(scratch);
                    _fwDataPath = scratch.ProjectId.Path;
                    new FwDataProjectLoader().SavePrivate(scratch);
                }
                Capture(_fwDataPath);
                _states = new SavedStates(Path.GetDirectoryName(_fwDataPath)!);
            }
            return _states.Restore("base", () => _fwDataPath!);
        }

        public void Dispose() => _states?.Dispose();
    }

    private readonly string _root = MachineScope.UniqueScratch("motif-gdr-stored-");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    public static TheoryData<string> Guides => new() { "sections", "links", "second-guide", "old-name" };

    [Theory]
    [MemberData(nameof(Guides))]
    public void TheStoredAnswerIsTheAnswerTheProjectGivesAndNeedsNoProject(string guide)
    {
        var path = Build(guide, guide switch
        {
            "links" => SeededGdrs.SeedLinks,
            "second-guide" => SeededGdrs.SeedSecondGuideWithRows,
            "old-name" => SeededGdrs.SeedOldListName,
            _ => null,
        });
        var baseline = BaselineFile(path);
        var stored = GuideReadFile.PathFor(baseline);
        var records = GdrQuery.ListWhole(new GdrListRequest(path)).Value!.Records;
        Assert.NotEmpty(records);
        Assert.False(File.Exists(stored));
        var shared = records.GroupBy(record => record.Abbreviation, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        var ids = records.SelectMany(record => new[] { record.Id, record.Abbreviation.ToLowerInvariant() })
            .Where(id => id.Length > 0 && !shared.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();
        // Each of these is read through the project, because nothing is stored when it starts.
        T FromProject<T>(Func<T> read)
        {
            File.Delete(stored);
            return read();
        }
        var list = FromProject(() => List(path));
        var shown = ids.Select(id => FromProject(() => Show(path, id))).ToArray();
        var markdown = ids.Select(id => FromProject(() => Markdown(path, id))).ToArray();

        Assert.True(File.Exists(stored));
        // A number two sections hold is refused by the project's own read, stored file or not.
        foreach (var number in shared.Where(number => number.Length > 0))
            Assert.Equal(RefusalCodes.GdrAmbiguous, GdrQuery.Show(new GdrShowRequest(path, number), TestActors.Person).Refusal!.Code);
        File.WriteAllText(baseline, "not a project");

        Assert.Equal(list, List(path));
        Assert.Equal(shown, ids.Select(id => Show(path, id)));
        Assert.Equal(markdown, ids.Select(id => Markdown(path, id)));
    }

    [Fact]
    public void AStoredAnswerStillSaysTheProjectWasSavedSince()
    {
        var path = Build("stale");
        Assert.False(GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person).Value!.IsStale);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
        File.WriteAllText(BaselineFile(path), "not a project");

        Assert.True(GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person).Value!.IsStale);
        Assert.True(GdrQuery.List(new GdrListRequest(path), TestActors.Person).Value!.IsStale);
    }

    [Fact]
    public void ADraftLaidOverAStoredSectionReadsAsItDoesOverTheProject()
    {
        var path = Build("as-of");
        var staged = GdrEditCommands.Decide(new GdrDecideRequest(path, "GDR-1", "this", "that", "because"), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var baseline = BaselineFile(path);
        File.Delete(GuideReadFile.PathFor(baseline));
        var request = new GdrShowRequest(path, "GDR-1", AsOf: staged.Value!.DraftName);
        var fromProject = Printed(GdrQuery.Show(request, TestActors.Person));
        Assert.Contains("because", fromProject.Markdown);
        File.WriteAllText(baseline, "not a project");

        Assert.Equal(fromProject, Printed(GdrQuery.Show(request, TestActors.Person)));
    }

    [Fact]
    public void ADamagedFileIsReadFromTheProjectAndWrittenAgain()
    {
        var path = Build("damaged");
        var expected = Printed(GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person));
        var stored = GuideReadFile.PathFor(BaselineFile(path));
        var whole = File.ReadAllText(stored);
        foreach (var damaged in new[] { "", "nonsense", whole[..(whole.Length / 2)], whole.Split('\n')[0] + "\n" })
        {
            File.WriteAllText(stored, damaged);
            Assert.Equal(expected, Printed(GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person)));
            Assert.Equal(whole, File.ReadAllText(stored));
        }
        Assert.Equal(RefusalCodes.GdrNotFound, GdrQuery.Show(new GdrShowRequest(path, "GDR-999"), TestActors.Person).Refusal!.Code);
    }

    public static TheoryData<Type> ShapingAssemblies => new()
    {
        typeof(SIL.Motif.Runner.Operations.GdrSectionOperationKinds),
        typeof(SIL.TextEditing.Markdown.DefaultObjectMapper),
        typeof(SIL.Motif.Contract.Ids.CanonicalId),
    };

    [Theory]
    [MemberData(nameof(ShapingAssemblies))]
    public void AFileAnotherBuildOfAShapingAssemblyWroteIsReadFromTheProjectAndWrittenAgain(Type inAssembly)
    {
        var path = Build("build-" + inAssembly.Name);
        var expected = Printed(GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person));
        var stored = GuideReadFile.PathFor(BaselineFile(path));
        var whole = File.ReadAllText(stored);
        var module = inAssembly.Assembly.ManifestModule.ModuleVersionId.ToString("N");
        Assert.Contains(module, whole.Split('\n')[0]);
        File.WriteAllText(stored, whole.Replace(module, Guid.NewGuid().ToString("N")));

        Assert.Equal(expected, Printed(GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person)));
        Assert.Equal(whole, File.ReadAllText(stored));
    }

    [Fact]
    public void SectionsThatCannotBeShownStillLeaveTheListStored()
    {
        // The second section is numbered with the first one's id, so that id names two sections.
        var id = "";
        var path = Build("unshowable", cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var records = SeededGdrs.Records(cache).PossibilitiesOS;
            id = CanonicalId.FromGuid(records[0].Guid).Value;
            records[1].Abbreviation.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(id, cache.DefaultAnalWs));
        }));
        var list = List(path);
        Assert.Equal(RefusalCodes.GdrAmbiguous, GdrQuery.Show(new GdrShowRequest(path, id), TestActors.Person).Refusal!.Code);
        File.WriteAllText(BaselineFile(path), "not a project");

        Assert.Equal(list, List(path));
        Assert.False(GdrQuery.Show(new GdrShowRequest(path, id), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ANewCaptureGivesTheNewTextAndTheReplacedFileGoesWithItsBaseline()
    {
        var path = Build("recapture");
        Assert.Equal("GDR-1", GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person).Value!.Record.Abbreviation);
        var replaced = GuideReadFile.PathFor(BaselineFile(path));
        Assert.True(File.Exists(replaced));

        var cache = new FwDataProjectLoader().LoadCache(path);
        try
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var record = SeededGdrs.Records(cache).PossibilitiesOS[0];
                record.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("title-again", cache.DefaultAnalWs));
            });
            new FwDataProjectLoader().SavePrivate(cache);
        }
        finally { cache.Dispose(); }
        Capture(path);

        Assert.False(File.Exists(replaced));
        Assert.Equal("title-again", GdrQuery.Show(new GdrShowRequest(path, "GDR-1"), TestActors.Person).Value!.Record.Title);
        Assert.Equal("title-again", GdrQuery.List(new GdrListRequest(path), TestActors.Person).Value!.Records[0].Title);
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value);

    private static (string Json, string Markdown) Printed(CommandOutcome<GdrShowResponse> outcome)
    {
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var shown = outcome.Value!;
        // Link data is compared unit by unit: JSON text would hide a unit it cannot carry.
        var units = string.Join(' ', shown.Discussion.SelectMany(paragraph => paragraph.Runs)
            .Select(run => string.Join(',', (run.ObjData ?? "").Select(unit => (int)unit))));
        return (Json(shown) + units, new GdrMarkdownView(shown, NewLangProjFixture.ProjectName).Text);
    }

    private static (string Json, string Markdown) Show(string path, string id) =>
        Printed(GdrQuery.Show(new GdrShowRequest(path, id), TestActors.Person));

    private static string List(string path)
    {
        var listed = GdrQuery.List(new GdrListRequest(path), TestActors.Person);
        Assert.True(listed.Succeeded, listed.Refusal?.Message);
        return Json(listed.Value);
    }

    private static string Markdown(string path, string id)
    {
        var markdown = GdrQuery.ShowMarkdown(new GdrShowRequest(path, id), NewLangProjFixture.ProjectName, TestActors.Person);
        Assert.True(markdown.Succeeded, markdown.Refusal?.Message);
        return markdown.Value!;
    }

    private string Build(string name, Action<LcmCache>? extra = null)
    {
        if (extra is null)
            return shared.RestoreDefault(pristine);
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, NewLangProjFixture.ProjectName + ".fwdata");
        using (var scratch = pristine.NewScratch())
        {
            SeededGdrs.Seed(scratch);
            extra(scratch);
            new FwDataProjectLoader().SavePrivate(scratch);
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(scratch.ProjectId.Path)!, directory);
        }
        Capture(path);
        return path;
    }

    private static void Capture(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, "baseline-root");
        Directory.CreateDirectory(root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    private static string BaselineFile(string path) => Assert.Single(Directory.GetFiles(
        Path.Combine(Path.GetDirectoryName(path)!, "baseline-root", "baselines"), "*.fwdata", SearchOption.AllDirectories));
}
