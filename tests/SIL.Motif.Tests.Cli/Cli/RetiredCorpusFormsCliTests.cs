using SIL.Motif.Host;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class RetiredCorpusFormsCliTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("retired-corpus-forms").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private (int Exit, string Output) Run(params string[] argv)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var environment = new Dictionary<string, string?> { [MotifSettings.WorkerRoot] = _root };
        var exit = global::SIL.Motif.Cli.Program.Run(argv, output, errors, environment, (_, _) => { });
        return (exit, output + errors.ToString());
    }

    [Theory]
    [InlineData("query", "corpus", "forms", "--corpus", "w.tsv", "forms", "where", "tokens>0")]
    [InlineData("query", "--corpus", "w.tsv", "forms", "where", "tokens>0")]
    [InlineData("query", "corpus", "forms")]
    public void EveryOldSpellingIsRefusedAndNamesTheReplacement(params string[] argv)
    {
        var (exit, output) = Run(argv);
        Assert.NotEqual(0, exit);
        Assert.Contains("query words --in corpus:<paths>", output);
        Assert.Contains("docs/corpus-forms-to-words.md", output);
    }
}
