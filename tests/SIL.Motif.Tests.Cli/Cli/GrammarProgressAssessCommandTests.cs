using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Cli;

/// <summary>The commands <c>grammar progress</c> names for unmeasured Source words run as written.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class GrammarProgressAssessCommandTests(PristineProjectFixture pristine, ITestOutputHelper output)
{
    [Fact]
    public async Task TheNamedCommandsMeasureAFolderSourceAndLeaveOutAWordWithASpace()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
        Directory.CreateDirectory(Path.Combine(corpora, "books"));
        // More words than a read parses by default.
        var words = Enumerable.Range(0, 1001)
            .Select(n => "ta" + string.Concat(n.ToString("D4").Select(digit => (char)('a' + digit - '0'))));
        File.WriteAllText(Path.Combine(corpora, "books", "one.txt"), string.Join(" ", words));
        File.WriteAllText(Path.Combine(corpora, "list.tsv"), "lok ma\t2\n");
        SIL.Motif.Tests.Scripture.SeededSourceList.AddList(scratch,
            new SIL.Motif.Tests.Scripture.SeededSourceList.Item("B", "B", "", "corpus", null, null, "books"));
        SIL.Motif.Tests.Scripture.SeededSourceList.AddList(scratch,
            new SIL.Motif.Tests.Scripture.SeededSourceList.Item("L", "L", "", "word-list", null, null, "list.tsv"));
        new FwDataProjectLoader().SavePrivate(scratch);
        var root = Path.Combine(Path.GetDirectoryName(path)!, "cli-root");
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var parser = FakeParser.Copy(Path.Combine(root, "parser"));

        var first = await CliInProcess.RunAsync(root, parser, false, "grammar", "progress", "--project", path);
        output.WriteLine(first.Output + first.Error);
        Assert.Contains("1,002 of 1,002 word(s)", first.Output);
        Assert.Contains("1 of them hold a space", first.Output);

        var named = first.Output[(first.Output.IndexOf("Run: motif query", StringComparison.Ordinal) + 5)..];
        named = named[..(named.IndexOf("--no-background", StringComparison.Ordinal) + "--no-background".Length)];
        var commands = named.Split(", then: ");
        Assert.Equal(2, commands.Length);
        foreach (var command in commands)
        {
            var start = CliProcess.CreateStartInfo(root, parser, false);
            var ran = CliInProcess.RunCommandLine(start, command.Replace("words.txt", Path.Combine(root, "words.txt"))["motif ".Length..]);
            output.WriteLine(ran.Output + ran.Error);
            Assert.Equal(0, ran.ExitCode);
        }

        var after = await CliInProcess.RunAsync(root, parser, false, "grammar", "progress", "--project", path);
        output.WriteLine(after.Output);
        Assert.Contains("1 of 1,002 word(s)", after.Output);
    }
}
