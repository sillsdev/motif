using System.Text;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Store;

public sealed class RegressionSelectionRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-repo-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private MotifDatabase Open()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        return MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project, MotifSchema.CurrentSchema, new Version(1, 0));
    }

    private static RegressionWordRecord Word(string form, string state = "Active") => new(form, state, "person", "ana",
        "2026-01-02T00:00:00Z", "a reading to keep", state == "Dormant" ? "2026-02-01T00:00:00Z" : null,
        state == "Dormant" ? "rare" : null, [], null);

    [Fact]
    public void AProjectHasAtMostOneRegressionSelection()
    {
        using var database = Open();
        var repository = new RegressionSelectionRepository(database);
        Assert.Null(repository.Get());
        Assert.True(repository.Create());
        Assert.False(repository.Create(10));
        Assert.Equal(RegressionSelectionRepository.DefaultLimit, repository.Get()!.Limit);
    }

    [Fact]
    public void ARegressionSelectionIsNotANamedSelectionAndTheNameIsReserved()
    {
        using var database = Open();
        var repository = new RegressionSelectionRepository(database);
        repository.Create();
        var named = new NamedSelectionRepository(database);
        Assert.Throws<ArgumentException>(() => named.Get("regression"));
        Assert.Null(named.GetDefault());
        Assert.Null(named.GetParsimony());
    }

    [Fact]
    public void AWordRoundTripsInNfdWithItsWholeRecord()
    {
        using var database = Open();
        var repository = new RegressionSelectionRepository(database);
        repository.Create();
        var composed = "café";
        var dormant = Word(composed, "Dormant") with
        {
            AddedSource = "proposal", AddedBy = "prop-7", GrammarObjects = ["rule:r1", "affix:a2"], ResultChangedUtc = "2026-03-01T00:00:00Z"
        };
        Assert.True(repository.Add(dormant));
        Assert.False(repository.Add(dormant));

        var stored = Assert.Single(repository.Get()!.Words);
        Assert.Equal(composed.Normalize(NormalizationForm.FormD), stored.Word);
        Assert.NotEqual(composed, stored.Word);
        Assert.Equal(dormant with { Word = stored.Word }, stored with { GrammarObjects = stored.GrammarObjects.ToArray() }, new WordComparer());
    }

    [Fact]
    public void AWordNeedsASelectionAndAStateMatchingItsSetAsideDate()
    {
        using var database = Open();
        var repository = new RegressionSelectionRepository(database);
        Assert.False(repository.Add(Word("kitabu")));
        repository.Create();
        Assert.ThrowsAny<Exception>(() => repository.Add(Word("kitabu", "Dormant") with { SetAsideUtc = null }));
        Assert.ThrowsAny<Exception>(() => repository.Add(Word("kitabu") with { SetAsideUtc = "2026-02-01T00:00:00Z" }));
    }

    [Fact]
    public void TheLimitRoundTrips()
    {
        using var database = Open();
        var repository = new RegressionSelectionRepository(database);
        Assert.False(repository.SetLimit(10));
        repository.Create(1234);
        Assert.Equal(1234, repository.Get()!.Limit);
        Assert.True(repository.SetLimit(77));
        Assert.Equal(77, repository.Get()!.Limit);
    }

    private sealed class WordComparer : IEqualityComparer<RegressionWordRecord>
    {
        public bool Equals(RegressionWordRecord? x, RegressionWordRecord? y) =>
            x is not null && y is not null && x.Word == y.Word && x.State == y.State && x.AddedSource == y.AddedSource &&
            x.AddedBy == y.AddedBy && x.AddedUtc == y.AddedUtc && x.AddedReason == y.AddedReason && x.SetAsideUtc == y.SetAsideUtc &&
            x.SetAsideReason == y.SetAsideReason && x.GrammarObjects.SequenceEqual(y.GrammarObjects) && x.ResultChangedUtc == y.ResultChangedUtc;
        public int GetHashCode(RegressionWordRecord obj) => obj.Word.GetHashCode(StringComparison.Ordinal);
    }
}
