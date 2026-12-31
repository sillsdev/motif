using System.Text.RegularExpressions;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A composer definition runs only where the person-only check stands in front of it.</summary>
public sealed class PersonOnlyGateArchitectureTests
{
    // The receiver of a call that runs a composer; static composer classes and the compose command are not one.
    private static readonly Regex DefinitionRun = new(@"(?<receiver>[\w)\]]+)[!?]?\.(Compose|ComposeReplacing)\(");

    [Fact]
    public void OnlyTheGatedDraftPathRunsAComposerDefinition()
    {
        var files = Directory.EnumerateFiles(Path.Combine(RepoPaths.FindRepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(file => DefinitionRun.Matches(File.ReadAllText(file)).Any(match =>
                match.Groups["receiver"].Value is var receiver && receiver is not ("ProposalCommands" or "IComposerDefinition") &&
                !(char.IsUpper(receiver[0]) && receiver.EndsWith("Composer", StringComparison.Ordinal))))
            .Select(Path.GetFileName);

        Assert.Equal(["ProposalCommands.SoundSystem.cs"], files);
    }
}
