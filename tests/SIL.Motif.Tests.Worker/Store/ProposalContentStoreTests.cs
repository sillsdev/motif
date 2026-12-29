using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class ProposalContentStoreTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-proposal-content-");

    public ProposalContentStoreTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void TheSameContentIsStoredOnceAndReadBack()
    {
        using var database = OpenDatabase();
        var content = Content();

        var first = ProposalContentStore.Write(database, content);
        var second = ProposalContentStore.Write(database, content);

        Assert.Equal(first, second);
        Assert.Equal(ContentFile(database), Assert.Single(Directory.GetFiles(database.FullPath + ".job-inputs")));
        Assert.Equal(content.ProposalJson, ProposalContentStore.Read(database, first).ProposalJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrDamagedContentIsRefusedAndWritingItAgainRepairsIt(bool damaged)
    {
        using var database = OpenDatabase();
        var content = Content();
        var reference = ProposalContentStore.Write(database, content);
        if (damaged) File.WriteAllText(ContentFile(database), "not gzip");
        else File.Delete(ContentFile(database));

        var refused = Assert.Throws<ProposalContentUnavailableException>(
            () => ProposalContentStore.Read(database, reference));

        Assert.Equal("job.proposal-content-unavailable", refused.Code);
        Assert.Contains("Queue it again", refused.Message, StringComparison.Ordinal);
        ProposalContentStore.Write(database, content);
        Assert.Equal(content.ProposalJson, ProposalContentStore.Read(database, reference).ProposalJson);
    }

    // Windows enforces these sharing modes; elsewhere the two cases pass without exercising a violation.
    [Fact]
    public void AReaderThatDeniesWritingDoesNotFailASecondWriteOfTheSameContent()
    {
        using var database = OpenDatabase();
        var content = Content();
        var reference = ProposalContentStore.Write(database, content);
        using var reader = new FileStream(ContentFile(database), FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.Equal(reference, ProposalContentStore.Write(database, content));
    }

    [Fact]
    public void ContentIsReadWhileAnotherProcessHoldsItsFileForWriting()
    {
        using var database = OpenDatabase();
        var content = Content();
        var reference = ProposalContentStore.Write(database, content);
        using var writer = new FileStream(ContentFile(database), FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);

        Assert.Equal(content.ProposalJson, ProposalContentStore.Read(database, reference).ProposalJson);
    }

    [Fact]
    public void ContentSweptBeforeItsJobIsStoredIsWrittenAgainWithTheJob()
    {
        using var database = OpenDatabase();
        var content = Content();
        var reference = ProposalContentStore.Write(database, content);
        Age(database);
        Assert.Equal(1, JobWordLists.RemoveUnreferenced(database, [], DateTime.UtcNow));

        new JobRepository(database).Create("job/swept", "project", "trial", Input(reference), "2026-01-01T00:00:00Z",
            beforeInsert: () => ProposalContentStore.Write(database, content));

        Assert.Equal(content.ProposalJson, ProposalContentStore.Read(database, reference).ProposalJson);
    }

    [Fact]
    public void TheSweepKeepsContentAStoredJobNames()
    {
        using var database = OpenDatabase();
        var reference = ProposalContentStore.Write(database, Content());
        Age(database);

        Assert.Equal(0, JobWordLists.RemoveUnreferenced(database, [Input(reference)], DateTime.UtcNow));
        Assert.Equal(1, JobWordLists.RemoveUnreferenced(database, [], DateTime.UtcNow));
    }

    [Fact]
    public void AnOlderBuildsTrialInputNamesItsProposalButCannotBeRead()
    {
        const string older = """{"proposalJson":"{\"proposalId\":\"proposal/older\"}"}""";
        using var database = OpenDatabase();

        Assert.Equal("proposal/older", ProposalRevisionReference.ProposalIdOf(older));
        var refused = Assert.Throws<ProposalContentUnavailableException>(() => TrialJobInput.Parse(older).Load(database));
        Assert.Contains("another Motif build", refused.Message, StringComparison.Ordinal);
    }

    private static FrozenProposalRevision Content() => FrozenProposalRevision.Create(
        $$"""{"contractVersions":{},"proposalId":"{{CanonicalId.Mint("proposal/").Value}}","operations":[]}""");

    private static string Input(ProposalRevisionReference reference) =>
        System.Text.Json.JsonSerializer.Serialize(new { proposal = reference });

    private static string ContentFile(MotifDatabase database) =>
        Assert.Single(Directory.GetFiles(database.FullPath + ".job-inputs", "*.proposal.json.gz"));

    private static void Age(MotifDatabase database) => File.SetLastWriteTimeUtc(ContentFile(database),
        DateTime.UtcNow - JobWordLists.UnreferencedGrace - TimeSpan.FromMinutes(1));

    private MotifDatabase OpenDatabase()
    {
        var project = new ProjectLocator(Path.Combine(_root, "content.fwdata"), "content");
        return MotifDatabase.OpenOwned(Path.Combine(_root, "content.motif.db"), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
