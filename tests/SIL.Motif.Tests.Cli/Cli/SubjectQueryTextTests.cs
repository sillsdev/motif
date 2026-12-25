using SIL.Motif.Cli;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Text output of a subject read prints every nested item in full, one indented line each.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class SubjectQueryTextTests(PristineProjectFixture pristine)
{
    private string Text(RichGrammar rich, string file, string select)
    {
        _ = rich;
        var flags = new Dictionary<string, string> { ["at"] = "file:" + file, ["where"] = "id is " + rich.SuffixEntry, ["select"] = select };
        var result = SubjectQueryCli.Run(["entries"], flags, asJson: false, TestActors.Person)!;
        Assert.Equal(0, result.ExitCode);
        return result.Output;
    }

    [Fact]
    public void NestedSensesFormsAndAnalysesPrintEveryColumn()
    {
        var file = pristine.CopyProjectFile();
        var rich = RichGrammarFixture.Add(file);
        var lines = Text(rich, file, "id,+senses,+forms,+msas").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var id = CanonicalId.FromGuid(rich.SuffixEntry).Value;
        Assert.Equal("# entries at file:" + file + ": 1 matched", lines[0]);
        Assert.Equal("# id\tsenses\tforms\tmsas", lines[1]);
        Assert.Equal(id + "\t1\t2\t1", lines[2]);
        var sense = lines.Single(line => line.StartsWith("  senses\t", StringComparison.Ordinal));
        Assert.Contains("gloss=seeded suffix", sense);
        Assert.Contains("id=", sense);
        Assert.Contains("msa=", sense);
        var forms = lines.Where(line => line.StartsWith("  forms\t", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, forms.Length);
        Assert.Contains("form=" + RichGrammarFixture.SuffixForm, forms[0]);
        Assert.Contains("kind=lexeme", forms[0]);
        Assert.Contains("environments=id=", forms[0]);
        Assert.Contains("name=" + RichGrammarFixture.EnvironmentText, forms[0]);
        Assert.Contains("name=SeededClass", forms[0]);
        Assert.Contains("kind=alternate", forms[1]);
        var msa = lines.Single(line => line.StartsWith("  msas\t", StringComparison.Ordinal));
        Assert.Contains("kind=inflectional", msa);
        Assert.Contains("name=SeededSlot", msa);
    }

    [Fact]
    public void DetailPrintsTheWholeItemOfAnObject()
    {
        var file = pristine.CopyProjectFile();
        var rich = RichGrammarFixture.Add(file);
        var flags = new Dictionary<string, string> { ["at"] = "file:" + file, ["where"] = "class is affix_template", ["select"] = "id,label,+detail" };
        var text = SubjectQueryCli.Run(["objects"], flags, asJson: false, TestActors.Person)!.Output;
        Assert.Contains("SeededTemplate", text);
        Assert.Contains(CanonicalId.FromGuid(rich.Template).Value, text);
        Assert.Contains("  detail\t", text);
        Assert.Contains("id=" + CanonicalId.FromGuid(rich.Template).Value, text);
    }

    [Fact]
    public void AffectedPrintsTheWordsWithNoSavedBaselineParse()
    {
        var answer = new System.Text.Json.Nodes.JsonObject
        {
            ["subject"] = "affected", ["at"] = "proposal-1", ["total"] = 0, ["rows"] = new System.Text.Json.Nodes.JsonArray(),
            ["affected"] = new System.Text.Json.Nodes.JsonObject { ["noBaselineRow"] = 7 },
        };

        var text = SubjectQueryCli.RenderText(answer, new Dictionary<string, string>(), ["affected"]);

        Assert.Contains("# noBaselineRow: 7\n", text);
    }

    [Fact]
    public void AffectedPrintsWhyTheScreenDidNotRun()
    {
        var answer = new System.Text.Json.Nodes.JsonObject
        {
            ["subject"] = "affected", ["at"] = "proposal-1", ["total"] = 0, ["rows"] = new System.Text.Json.Nodes.JsonArray(),
            ["screenCost"] = new System.Text.Json.Nodes.JsonObject
                { ["line"] = "No screen: it would cost about 95 s, parsing everything about 36 s." },
        };

        var text = SubjectQueryCli.RenderText(answer, new Dictionary<string, string>(), ["affected"]);

        Assert.Contains("# No screen: it would cost about 95 s, parsing everything about 36 s.\n", text);
    }

    [Fact]
    public void AnAnswerFromAnIncompleteOrPartlyReadParsePrintsItsNotes()
    {
        var answer = System.Text.Json.Nodes.JsonNode.Parse("""
            {"subject":"words","at":"baseline","total":0,"rows":[],
             "readingsInfo":{"complete":false,"note":"Read without se.ldml."},
             "vsInfo":{"complete":true,"note":"Nothing to warn of."},
             "realizes":[{"parse":{"note":"Read without tr.ldml."}}]}
            """)!.AsObject();

        var text = SubjectQueryCli.RenderText(answer, new Dictionary<string, string>(), ["words"]);

        Assert.Contains("# warning: Read without se.ldml.\n", text);
        Assert.Contains("# warning: Read without tr.ldml.\n", text);
        Assert.DoesNotContain("Nothing to warn of.", text);
    }

    [Fact]
    public void WordsQueryWithoutAtPrintsMissingAtWarningInTextAndJson()
    {
        var folder = Directory.CreateTempSubdirectory("motif-words-at-warn");
        try
        {
            var words = Path.Combine(folder.FullName, "words.tsv");
            File.WriteAllText(words, "kaon\t3\n");
            var flags = new Dictionary<string, string> { ["in"] = "file:" + words, ["select"] = "form,readings" };

            var text = SubjectQueryCli.Run(["words"], flags, asJson: false, TestActors.Person)!;
            Assert.Equal(0, text.ExitCode);
            Assert.Contains("# warning: readings needs a grammar state", text.Output, StringComparison.Ordinal);
            Assert.Contains("--at baseline", text.Output, StringComparison.Ordinal);

            var json = SubjectQueryCli.Run(["words"], flags, asJson: true, TestActors.Person)!;
            Assert.Equal(0, json.ExitCode);
            var parsed = System.Text.Json.Nodes.JsonNode.Parse(json.Output)!.AsObject();
            var warning = Assert.Single(parsed["warnings"]!.AsArray())!.GetValue<string>();
            Assert.Contains("readings needs a grammar state", warning, StringComparison.Ordinal);
            Assert.Contains("--at baseline", warning, StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void ManifestsReceiptRendersTextAndExitsZeroWithoutJson()
    {
        var receipt = System.Text.Json.Nodes.JsonNode.Parse("""
            {"dir":"/tmp/out","jobId":"job-1","manifests":[{"kind":"lost","path":"/tmp/out/lost.tsv","rows":3,"readings":5,"sha256":"abc123"}],
             "remapped":{"path":"/tmp/out/remapped.tsv","rows":1,"readings":2,"digest":"d1"},
             "senseChanges":{"path":"/tmp/out/sense.tsv","rows":0,"pairs":0,"digest":"d2"}}
            """)!.AsObject();

        var result = SubjectQueryCli.Finish(
            SIL.Motif.Contract.Commands.CommandOutcome<System.Text.Json.Nodes.JsonObject>.Success(receipt),
            asJson: false, new Dictionary<string, string>(), ["readings"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("# manifests for trial job-1 in /tmp/out", result.Output, StringComparison.Ordinal);
        Assert.Contains("# manifest lost: 3 rows (5 readings) -> /tmp/out/lost.tsv (abc123)", result.Output, StringComparison.Ordinal);
        Assert.Contains("# remapped: 1 rows (2 readings) -> /tmp/out/remapped.tsv", result.Output, StringComparison.Ordinal);
        Assert.Contains("# senseChanges: 0 rows (0 pairs) -> /tmp/out/sense.tsv", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestsReceiptOmitsTrailingArrowWhenOptionalPathsAreNullAndCleansNewlines()
    {
        var receipt = System.Text.Json.Nodes.JsonNode.Parse("""
            {"dir":"/tmp/out","jobId":"job\t1\n2","manifests":[{"kind":"lost","path":"/tmp/out/lost.tsv","rows":0,"readings":0,"sha256":"abc"}],
             "remapped":{"path":null,"rows":0,"readings":0,"digest":null},
             "senseChanges":{"path":null,"rows":0,"pairs":0,"digest":null}}
            """)!.AsObject();

        var result = SubjectQueryCli.Finish(
            SIL.Motif.Contract.Commands.CommandOutcome<System.Text.Json.Nodes.JsonObject>.Success(receipt),
            asJson: false, new Dictionary<string, string>(), ["readings"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("# manifests for trial job 1 2 in /tmp/out\n", result.Output, StringComparison.Ordinal);
        Assert.Contains("# remapped: 0 rows (0 readings)\n", result.Output, StringComparison.Ordinal);
        Assert.Contains("# senseChanges: 0 rows (0 pairs)\n", result.Output, StringComparison.Ordinal);
    }
}
