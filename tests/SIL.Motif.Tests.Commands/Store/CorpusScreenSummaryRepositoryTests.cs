using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Store;

public sealed class CorpusScreenSummaryRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-screen-repo-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static StoredCorpusScreen Screen(int n) =>
        new("parse-input-digest", "g" + n, "c", "interim: full parse", "p", null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(n).ToString("O"), "{}");

    [Fact]
    public void TheStoreKeepsTheNewestTwoHundredScreens()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new CorpusScreenSummaryRepository(database);

        for (var n = 0; n < 205; n++) repository.Record(Screen(n));

        var kept = repository.List(1000);
        Assert.Equal(CorpusScreenSummaryRepository.Capacity, kept.Count);
        Assert.Equal("g204", kept[0].GrammarDigest);
        Assert.Equal("g5", kept[^1].GrammarDigest);
        Assert.DoesNotContain(kept, screen => screen.GrammarDigest == "g4");
    }

    [Fact]
    public void ARepeatedScreenReplacesItsRowAndDoesNotEvictAnother()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        using var database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
        var repository = new CorpusScreenSummaryRepository(database);
        repository.Record(Screen(1));
        repository.Record(Screen(2));
        repository.Record(Screen(1) with { TakenUtc = Screen(3).TakenUtc });

        var kept = repository.List(10);
        Assert.Equal(["g1", "g2"], kept.Select(screen => screen.GrammarDigest));
    }
}
