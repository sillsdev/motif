using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Commands;

public sealed class ReadVerbStoreAccessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-read-choke-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public ReadVerbStoreAccessTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(_project, "<languageproject/>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private CommandOutcome<string> Write() => ProjectStoreCommand.Run<string>(_project, "1.0",
        (_, _) => CommandOutcome<string>.Success("wrote"));

    [Fact]
    public void AReadVerbThatOpensTheStoreForWritingFailsNamingTheVerb()
    {
        using var scope = ReadVerbStoreAccess.BeginRead("made-up read");
        var failure = Assert.Throws<ReadVerbWriteException>(Write);
        Assert.Contains("'made-up read'", failure.Message);
        Assert.Equal([_project], Directory.GetFiles(_root));
    }

    [Fact]
    public void AReadVerbThatOpensTheStoreForWritingInsideATaskStillFails()
    {
        using var scope = ReadVerbStoreAccess.BeginRead("made-up read");
        Assert.Throws<ReadVerbWriteException>(() => Task.Run(Write).GetAwaiter().GetResult());
    }

    [Fact]
    public void AWritingVerbIsUnaffectedAndTheScopeEndsWithTheVerb()
    {
        using (ReadVerbStoreAccess.BeginRead("made-up read")) { }
        Assert.True(Write().Succeeded);
    }

    [Fact]
    public void AReadVerbMayReadAnExistingStoreAndMayWriteOnlyInsideAnAllowedStep()
    {
        Assert.True(Write().Succeeded);
        using var scope = ReadVerbStoreAccess.BeginRead("made-up read");
        var read = ProjectStoreCommand.ReadExisting<string>(_project, CommandOutcome<string>.Success("absent"),
            (_, _) => CommandOutcome<string>.Success("read"));
        Assert.Equal("read", read.Value);
        using (ReadVerbStoreAccess.AllowWrites()) Assert.True(Write().Succeeded);
        Assert.Throws<ReadVerbWriteException>(Write);
    }
}
