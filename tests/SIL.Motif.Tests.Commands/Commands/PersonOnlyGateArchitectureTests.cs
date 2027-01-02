using System.Text.RegularExpressions;
using SIL.Motif.Generator;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A composer definition runs only where the person-only check stands in front of it.</summary>
public sealed class PersonOnlyGateArchitectureTests
{
    // Matches receiver.Method( across line breaks and member chains.
    private static readonly Regex DefinitionRun = new(
        @"(?<dot>\.\s*)?(?<receiver>[\w)\]}]+)[!?]?\s*\.\s*(?<method>Compose|ComposeReplacing|Lower|LowerReplacing)\s*\(");

    [Fact]
    public void OnlyTheGatedDraftPathRunsAComposerDefinition()
    {
        var files = Directory.EnumerateFiles(Path.Combine(RepoPaths.FindRepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(file => UngatedCalls(Path.GetFileName(file), File.ReadAllText(file)).Count > 0)
            .Select(Path.GetFileName);

        Assert.Empty(files);
    }

    [Theory]
    [InlineData("definition\n    .Compose(cache, input, id, mint);")]
    [InlineData("definition.\n    Compose(cache, input, id, mint);")]
    [InlineData("definition\n    .ComposeReplacing\n    (cache, input, id, mint);")]
    [InlineData("step.Composer.Compose(cache, input, id, mint);")]
    [InlineData("step.Composer.ComposeReplacing(cache, input, id, mint);")]
    [InlineData("definition.Lower(context, intent);")]
    [InlineData("definition.LowerReplacing(context, intent);")]
    [InlineData("new AuthorLexicalEntryDefinition().Lower(context, intent);")]
    public void CatchesUngatedComposerDefinitionCalls(string snippet)
    {
        Assert.NotEmpty(UngatedCalls("SomeCommand.cs", snippet));
    }

    [Theory]
    [InlineData("ProposalCommands.Compose(request, actor);")]
    [InlineData("IComposerDefinition.Compose(cache, input, id, mint);")]
    [InlineData("AuthorLexicalEntryComposer.Compose(cache, intent);")]
    [InlineData("SelectionComposer.Compose(cache, request, repo, token);")]
    [InlineData("OnlyViaLowering.Lower(where);")]
    [InlineData("resolved.Lowerer.Lower(cache, plan);")]
    public void AllowsStaticAndNonComposerCallers(string snippet)
    {
        Assert.Empty(UngatedCalls("SomeCommand.cs", snippet));
    }

    private static IReadOnlyList<string> UngatedCalls(string fileName, string source) =>
        DefinitionRun.Matches(source)
            .Where(match => !IsAllowed(fileName, source, match))
            .Select(match => match.Value)
            .ToArray();

    private static bool IsAllowed(string fileName, string source, Match match)
    {
        var receiver = match.Groups["receiver"].Value;
        var method = match.Groups["method"].Value;
        var hasDot = match.Groups["dot"].Success;
        if (method is "Compose" or "ComposeReplacing")
        {
            if (!hasDot && receiver is "ProposalCommands" or "IComposerDefinition") return true;
            if (!hasDot && char.IsUpper(receiver[0]) && receiver.EndsWith("Composer", StringComparison.Ordinal)) return true;
            return fileName == "ProposalCommands.SoundSystem.cs";
        }
        if (!hasDot && char.IsUpper(receiver[0]) && receiver.EndsWith("Lowering", StringComparison.Ordinal)) return true;
        if (hasDot && receiver == "Lowerer") return true;
        if (fileName == "RecordChangeSetLowerer.cs" && !hasDot && receiver == "run" && method == "Lower") return true;
        if (receiver == "}" && method == "Lower")
        {
            var lineStart = source.LastIndexOf('\n', match.Index) + 1;
            if (source[lineStart..match.Index].Contains("new RecordChangeSetLowerer(", StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
