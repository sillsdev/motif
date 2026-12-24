using SIL.Motif.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Review;

/// <summary>A Trial's before side reads the words of its Coverage Assessments and of no other Kind.</summary>
public sealed class TrialBeforeReadTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.Tests.CommandScratch", Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;

    public TrialBeforeReadTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    public void Dispose()
    {
        _database.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void OnlyCoverageWordsAreReadAndAMissingAssessmentStillReachesTheRead()
    {
        var repository = new AssessmentRepository(_database);
        NewAssessmentRecord Record(string id, string kind) => new(
            id, null, null, "pangloss", kind, "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("fixture", ["word"]), "none", "1"),
            "{}", "outcome", "semantic", "sha256:source", "model", "pipeline", 0,
            new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])], null),
            DateTimeOffset.UtcNow.ToString("O"));
        repository.Record(Record("coverage", "Coverage"));
        repository.Record(Record("correctness", "Correctness"));
        var read = new List<string>();
        AssessmentRecord Read(string id)
        {
            read.Add(id);
            return repository.Get(id);
        }

        var before = Trials.MergeBefore(_database, repository.Get("coverage"), ["coverage", "correctness"], Read);

        Assert.Equal("coverage", before!.AssessmentId);
        Assert.Equal(["coverage"], read);
        Assert.Throws<KeyNotFoundException>(() =>
            Trials.MergeBefore(_database, repository.Get("coverage"), ["gone"], Read));
    }
}
