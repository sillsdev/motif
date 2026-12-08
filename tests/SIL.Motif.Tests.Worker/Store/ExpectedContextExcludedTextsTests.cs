using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

/// <summary>A write made against a default Selection is current only while the Texts it kept out are the ones it was read with (#1332).</summary>
public sealed class ExpectedContextExcludedTextsTests : IDisposable
{
    private static readonly Guid Kept = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid Excluded = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-expected-excluded-" + Guid.NewGuid().ToString("N"));
    private readonly MotifDatabase _database;
    private readonly BaselineToken _baseline = new("project", "sha256:" + new string('a', 64), "1",
        "2026-08-29T00:00:00Z", "sha256:" + new string('b', 64));

    public ExpectedContextExcludedTextsTests()
    {
        Directory.CreateDirectory(_root);
        var project = new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project");
        _database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
        new NamedSelectionRepository(_database).SetDefault("Default", [], [],
            new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), null, null, [Excluded]);
    }

    public void Dispose()
    {
        _database.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private bool IsCurrent(IReadOnlyList<Guid> measuredTexts, IReadOnlyList<Guid> declaredExcluded)
    {
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var expected = new ExpectedContext(_baseline)
        {
            TextIds = measuredTexts,
            SelectionEvidence = new SelectionEvidenceExpectation("default", "Default", [], [], null, null, [], [], [])
            { DeclarationExcludedTextIds = declaredExcluded },
        };
        return ExpectedContextRepository.IsCurrentSelectionEvidence(_database, connection, transaction, "project", expected);
    }

    [Fact]
    public void AReadOfTheNonExcludedTextsIsCurrent() => Assert.True(IsCurrent([Kept], [Excluded]));

    [Fact]
    public void AReadThatMeasuredTheExcludedTextIsNotCurrent() => Assert.False(IsCurrent([Kept, Excluded], [Excluded]));

    [Fact]
    public void AReadMadeBeforeTheExclusionWasSavedIsNotCurrent() => Assert.False(IsCurrent([Kept, Excluded], []));
}
