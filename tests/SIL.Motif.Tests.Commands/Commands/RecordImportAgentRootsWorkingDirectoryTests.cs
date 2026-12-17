using SIL.Motif.Commands.Records;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's relative record file is read against the working directory the caller names, the same one the allowed root uses.</summary>
public sealed class RecordImportAgentRootsWorkingDirectoryTests
{
    [Fact]
    public void ARelativeFileResolvesAgainstTheGivenWorkingDirectoryNotTheProcessOne()
    {
        using var directory = TestTempDirectory.Create("motif-agent-roots-cwd-");
        using var projectFolder = TestTempDirectory.Create("motif-agent-roots-project-");
        var project = Path.Combine(projectFolder.FullName, "p.fwdata");
        File.WriteAllText(Path.Combine(directory.FullName, "records.jsonl"), "{}");

        Assert.Null(RecordImportCommand.RefuseOutsideAgentRoots(project, "records.jsonl", directory.FullName));
    }
}
