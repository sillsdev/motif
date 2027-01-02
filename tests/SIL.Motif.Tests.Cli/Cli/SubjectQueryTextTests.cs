using SIL.LCModel;
using SIL.Motif.Cli;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Text output of a subject read prints every nested item in full, one indented line each.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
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
    public void PartOfSpeechTextShowsDefaultInflectionClassAndDetail()
    {
        var file = pristine.CopyProjectFile();
        var rich = RichGrammarFixture.Add(file);
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using (var lease = SIL.Motif.Host.LcmUtils.ProjectApplyLease.TryAcquire(file)!)
        using (var cache = loader.LoadCacheForWrite(file, lease))
        {
            var services = cache.ServiceLocator;
            var anal = cache.DefaultAnalWs;
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var noun = services.GetInstance<SIL.LCModel.IPartOfSpeechRepository>().AllInstances()
                    .Single(pos => pos.Name.get_String(anal).Text == "SeededNoun");
                noun.DefaultInflectionClassRA = services.GetInstance<SIL.LCModel.IMoInflClassRepository>().GetObject(rich.InflectionClass);
            });
            loader.Save(cache);
        }

        var flags = new Dictionary<string, string>
        {
            ["at"] = "file:" + file,
            ["where"] = "class is part_of_speech and label is SeededNoun",
            ["select"] = "id,label,default-inflection-class,+detail",
        };
        var text = SubjectQueryCli.Run(["objects"], flags, asJson: false, TestActors.Person)!.Output;
        Assert.Contains("# id\tlabel\tdefaultInflectionClass\tdetail", text);
        Assert.Contains("\tSeededNoun\tSeededClass\t1", text);
        Assert.Contains("defaultInflectionClass=id=" + CanonicalId.FromGuid(rich.InflectionClass).Value + ";name=SeededClass", text);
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
    public void WordsQueryOverFolderWithProjectPrintsUndeclaredMarkWarningsInTextAndJson()
    {
        var folder = Directory.CreateTempSubdirectory("motif-words-split-warn");
        try
        {
            var project = pristine.CopyProjectFile();
            var tag = SIL.Motif.Host.Projects.FwDataIdentityReader.Read(project).WritingSystems
                .First(ws => ws.Kind == SIL.Motif.Contract.Responses.WritingSystemKind.Vernacular && ws.IsDefault).Id;
            var store = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore")).FullName;
            SIL.Motif.Host.LcmUtils.FwDataProjectLoader.Init();
            var definition = new SIL.LCModel.Core.WritingSystems.CoreWritingSystemDefinition(tag);
            new SIL.WritingSystems.LdmlDataMapper(new SIL.WritingSystems.WritingSystemFactory())
                .Write(Path.Combine(store, tag + ".ldml"), definition, null);

            var texts = Directory.CreateDirectory(Path.Combine(folder.FullName, "texts")).FullName;
            File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de ev\u2019de ev\u2019de az-\u00e7ok");

            var flags = new Dictionary<string, string> { ["in"] = "corpus:" + texts, ["project"] = project };
            var text = SubjectQueryCli.Run(["words"], flags, asJson: false, TestActors.Person)!;
            Assert.Equal(0, text.ExitCode);
            Assert.Contains("# warning: The folder's words are parted at U+0027 (') between letters or digits 1 time,", text.Output, StringComparison.Ordinal);
            Assert.Contains("# warning: The folder's words are parted at U+002D (-) between letters or digits 1 time,", text.Output, StringComparison.Ordinal);
            Assert.Contains("# warning: The folder's words are parted at U+2019 (\u2019) between letters or digits 2 times,", text.Output, StringComparison.Ordinal);

            var json = SubjectQueryCli.Run(["words"], flags, asJson: true, TestActors.Person)!;
            Assert.Equal(0, json.ExitCode);
            var parsed = System.Text.Json.Nodes.JsonNode.Parse(json.Output)!.AsObject();
            var warnings = parsed["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).ToArray();
            Assert.Collection(warnings,
                w => Assert.Contains("U+0027 (') between letters or digits 1 time,", w, StringComparison.Ordinal),
                w => Assert.Contains("U+002D (-) between letters or digits 1 time,", w, StringComparison.Ordinal),
                w => Assert.Contains("U+2019 (\u2019) between letters or digits 2 times,", w, StringComparison.Ordinal));
            Assert.Contains("U+0027", parsed["corpus"]!["splitting"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("U+2019", parsed["corpus"]!["splitting"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void WordsQueryOverFolderWithoutProjectPrintsApproximateSplittingWarningInTextAndJson()
    {
        var folder = Directory.CreateTempSubdirectory("motif-words-approx-warn");
        try
        {
            var texts = Directory.CreateDirectory(Path.Combine(folder.FullName, "texts")).FullName;
            File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de");

            var flags = new Dictionary<string, string> { ["in"] = "corpus:" + texts };
            var text = SubjectQueryCli.Run(["words"], flags, asJson: false, TestActors.Person)!;
            Assert.Equal(0, text.ExitCode);
            Assert.Contains("# warning: No project was given, so the folder's words are split approximately", text.Output, StringComparison.Ordinal);

            var json = SubjectQueryCli.Run(["words"], flags, asJson: true, TestActors.Person)!;
            Assert.Equal(0, json.ExitCode);
            var parsed = System.Text.Json.Nodes.JsonNode.Parse(json.Output)!.AsObject();
            var warning = Assert.Single(parsed["warnings"]!.AsArray())!.GetValue<string>();
            Assert.Contains("split approximately", warning, StringComparison.Ordinal);
            Assert.Equal(SIL.Motif.Contract.Query.Corpus.CorpusWordList.ApproximateSplitting, parsed["corpus"]!["splitting"]!.GetValue<string>());
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void WordsQueryPairsOverFolderWithProjectPrintsUndeclaredMarkWarningInTextAndJson()
    {
        var folder = Directory.CreateTempSubdirectory("motif-words-pair-warn");
        try
        {
            var project = pristine.CopyProjectFile();
            var tag = SIL.Motif.Host.Projects.FwDataIdentityReader.Read(project).WritingSystems
                .First(ws => ws.Kind == SIL.Motif.Contract.Responses.WritingSystemKind.Vernacular && ws.IsDefault).Id;
            var store = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project)!, "WritingSystemStore")).FullName;
            SIL.Motif.Host.LcmUtils.FwDataProjectLoader.Init();
            var definition = new SIL.LCModel.Core.WritingSystems.CoreWritingSystemDefinition(tag);
            new SIL.WritingSystems.LdmlDataMapper(new SIL.WritingSystems.WritingSystemFactory())
                .Write(Path.Combine(store, tag + ".ldml"), definition, null);

            var texts = Directory.CreateDirectory(Path.Combine(folder.FullName, "texts")).FullName;
            File.WriteAllText(Path.Combine(texts, "a.txt"), "ev'de ev de");

            var flags = new Dictionary<string, string> { ["in"] = "corpus:" + texts, ["project"] = project, ["pair"] = "suffix" };
            var text = SubjectQueryCli.Run(["words"], flags, asJson: false, TestActors.Person)!;
            Assert.Equal(0, text.ExitCode);
            Assert.Contains("# warning: The folder's words are parted at U+0027 (') between letters or digits 1 time,", text.Output, StringComparison.Ordinal);

            var json = SubjectQueryCli.Run(["words"], flags, asJson: true, TestActors.Person)!;
            Assert.Equal(0, json.ExitCode);
            var parsed = System.Text.Json.Nodes.JsonNode.Parse(json.Output)!.AsObject();
            Assert.Contains(parsed["warnings"]!.AsArray().Select(w => w!.GetValue<string>()),
                w => w.Contains("U+0027 (') between letters or digits 1 time,", StringComparison.Ordinal));
            Assert.Equal(SIL.Motif.Contract.Query.Corpus.CorpusWordList.FromProject, parsed["corpus"]!["writingSystemSource"]!.GetValue<string>());
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
