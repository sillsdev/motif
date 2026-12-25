using System.Text.RegularExpressions;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Sources;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>A dangling reference inside a Text's analysis warns without stopping the Source index rebuild.</summary>
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class FieldWorksTextsDanglingRefTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-texts-dangling-");
    private readonly List<IDisposable> _disposables = [];

    [Theory]
    [InlineData("Morph", "MorphRA")]
    [InlineData("Msa", "MsaRA")]
    public void ADanglingMorphBundleReferenceStillBuildsTheTextsIndexAndWarnsWithTextAndWord(string xmlTag, string field)
    {
        Directory.CreateDirectory(_root);
        _disposables.Add(MotifSettings.Push((MotifSettings.UserDataHome, _root)));
        var projectDir = Path.Combine(_root, xmlTag);
        Directory.CreateDirectory(projectDir);
        string fwDataPath;
        string projectId;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            new FwDataProjectLoader().SavePrivate(cache);
            projectId = cache.LangProject.Guid.ToString();
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(cache.ProjectId.Path)!, projectDir);
            fwDataPath = Path.Combine(projectDir, Path.GetFileName(cache.ProjectId.Path));
        }

        var missing = Guid.NewGuid().ToString("D");
        var xml = File.ReadAllText(fwDataPath);
        var pattern = new Regex($"(<{xmlTag}>\\s*<objsur guid=\")([0-9a-fA-F-]+)(\" t=\"r\" />\\s*</{xmlTag}>)");
        var match = pattern.Match(xml);
        Assert.True(match.Success, $"Expected a <{xmlTag}> reference in the seeded project.");
        File.WriteAllText(fwDataPath, pattern.Replace(xml, $"${{1}}{missing}${{3}}", 1));

        var project = new ProjectLocator(fwDataPath, projectId);
        using var database = MotifDatabase.OpenOwned(Path.Combine(projectDir, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));

        var outcome = SourceIndexRefresh.Run(database);
        Assert.Equal(JobStatus.Completed, outcome.Status);

        var repository = new SourceIndexRepository(database);
        var state = repository.ReadState(FieldWorksTextsIndex.SourceId);
        Assert.NotNull(state);
        Assert.Equal("ready", state!.Status);
        var identity = SourceIndexIdentity.Parse(state.IdentityJson);
        Assert.NotNull(identity?.Warnings);
        var warning = Assert.Single(identity!.Warnings!);
        Assert.Contains(SeededProject.TextTitle, warning, StringComparison.Ordinal);
        Assert.Contains(SeededProject.AnalysedWordForm, warning, StringComparison.Ordinal);
        Assert.Contains(field, warning, StringComparison.Ordinal);
        Assert.Contains(missing, warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ADanglingSegmentReferenceStillBuildsTheTextsIndexAndWarns()
    {
        Directory.CreateDirectory(_root);
        _disposables.Add(MotifSettings.Push((MotifSettings.UserDataHome, _root)));
        var projectDir = Path.Combine(_root, "segment");
        Directory.CreateDirectory(projectDir);
        string fwDataPath;
        string projectId;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            new FwDataProjectLoader().SavePrivate(cache);
            projectId = cache.LangProject.Guid.ToString();
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(cache.ProjectId.Path)!, projectDir);
            fwDataPath = Path.Combine(projectDir, Path.GetFileName(cache.ProjectId.Path));
        }

        var missing = Guid.NewGuid().ToString("D");
        var xml = File.ReadAllText(fwDataPath);
        var pattern = new Regex("(<Segments>\\s*<objsur guid=\")([0-9a-fA-F-]+)(\" t=\"o\" />)");
        var match = pattern.Match(xml);
        Assert.True(match.Success, "Expected a <Segments> owning reference in the seeded project.");
        File.WriteAllText(fwDataPath, pattern.Replace(xml, $"${{1}}{missing}${{3}}", 1));

        var project = new ProjectLocator(fwDataPath, projectId);
        using var database = MotifDatabase.OpenOwned(Path.Combine(projectDir, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));

        var outcome = SourceIndexRefresh.Run(database);
        Assert.Equal(JobStatus.Completed, outcome.Status);

        var repository = new SourceIndexRepository(database);
        var state = repository.ReadState(FieldWorksTextsIndex.SourceId);
        Assert.NotNull(state);
        Assert.Equal("ready", state!.Status);
        var identity = SourceIndexIdentity.Parse(state.IdentityJson);
        Assert.NotNull(identity?.Warnings);
        Assert.NotEmpty(identity!.Warnings!);
        Assert.Contains(identity.Warnings, warning => warning.Contains(missing, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        foreach (var item in _disposables) item.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
