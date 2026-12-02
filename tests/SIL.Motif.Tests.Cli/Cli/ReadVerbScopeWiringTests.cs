using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class ReadVerbScopeWiringTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-read-scope-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void OpenForWriting()
    {
        Directory.CreateDirectory(_root);
        var project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(project, "<languageproject/>");
        ProjectStoreCommand.Run<string>(project, "1.0", (_, _) => CommandOutcome<string>.Success("wrote"));
    }

    [Fact]
    public void EveryCatalogReadVerbGetsTheReadScopeAndNoOtherVerbDoes()
    {
        foreach (var command in CommandCatalog.All)
        {
            using var scope = global::SIL.Motif.Cli.Program.ReadVerbScope(command);
            if (command.Agent == AgentClass.Read)
            {
                Assert.NotNull(scope);
                var failure = Assert.Throws<SIL.Motif.Host.Store.ReadVerbWriteException>(OpenForWriting);
                Assert.Equal(command.Name, failure.Verb);
            }
            else
                Assert.Null(scope);
        }
    }
}
