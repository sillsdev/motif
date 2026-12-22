using SIL.Motif.Host;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Every path that stages an operation records its composer, and the entries subject names the Proposal that made each entry.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ProvenanceCliTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-provenance-");
    private readonly string _project;
    private readonly string _vernacular;

    public ProvenanceCliTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        using var scratch = pristine.NewScratch();
        _project = scratch.ProjectId.Path;
        _vernacular = scratch.WritingSystemFactory.GetStrFromWs(scratch.DefaultVernWs);
    }

    [Fact]
    public void OriginWithoutAProjectIsRefusedNamingTheProjectOption()
    {
        var result = Run("query", "entries", "--at", "file:" + _project, "--select", "id,origin", "--limit", "1", "--json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--project", result.Output + result.Error);
        Assert.Contains("origin", result.Output + result.Error);
    }

    [Fact]
    public void OriginOfAProjectWithNoMotifStoreIsRefusedRatherThanEmpty()
    {
        var result = Run("query", "entries", "--project", _project, "--at", "file:" + _project, "--select", "id,origin", "--limit", "1", "--json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("query.state-unavailable", result.Output + result.Error);
        Assert.Contains("no Motif store", result.Output + result.Error);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { }
    }

    private CliProcessResult Run(params string[] arguments) =>
        CliInProcess.Run(Path.Combine(_root, "machine"), FakeParser.ExecutablePath, true, arguments);

    private JsonNode RunJson(params string[] arguments)
    {
        var result = Run(arguments);
        Assert.True(result.ExitCode == 0 && result.Output.StartsWith("{"), string.Join(' ', arguments) + "\n" + result.Error + result.Output);
        return JsonNode.Parse(result.Output)!;
    }

    private string FinalizeAndApply(string draft)
    {
        Assert.Equal(0, Run("label", "--project", _project, "--draft", draft, "Provenance " + draft).ExitCode);
        var draftId = Regex.Match(Run("show", draft, "--project", _project, "--json").Output, "\"proposalId\":\\s*\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal(0, Run("proposal", "rationale", draftId, "--project", _project, "--text", "Provenance is under test.").ExitCode);
        DraftRationale.EnsureBlack(_project, "1.0", draft);
        var finalized = Run("finalize", "--project", _project, "--draft", draft);
        Assert.True(finalized.ExitCode == 0, finalized.Error + finalized.Output);
        var dryRun = DryRunJobRunner.Run(_project, "1.0", draftId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        RunJson("apply", "--proposal", draftId, "--project", _project, "--force", "--json");
        return draftId;
    }

    private string AuthorEntry()
    {
        var stem = CanonicalId.FromGuid(new Guid("d7f713e8-e8cf-11d3-9764-00c04f186933")).Value;
        var intents = Path.Combine(_root, "entry.json");
        File.WriteAllText(intents, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-part-of-speech", @as = "noun", intent = new { name = "noun", ws = "en", abbreviation = "n" } },
                new
                {
                    verb = "compose-author-lexical-entry", @as = "entry",
                    intent = new { form = "kiti", formWs = _vernacular, morphType = stem, gloss = "chair", analysisWs = "en", msa = new { kind = "stem", category = "@noun" } },
                },
            },
        }));
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "entry").ExitCode);
        var composed = Run("compose-batch", "--project", _project, "--draft", "entry", "--intents", intents);
        Assert.True(composed.ExitCode == 0, composed.Error + composed.Output);
        return FinalizeAndApply("entry");
    }

    [Fact]
    public void TheEntriesSubjectNamesTheProposalAndComposerThatMadeEachEntry()
    {
        var proposal = AuthorEntry();

        var rows = RunJson("query", "entries", "--project", _project, "--at", "file:" + _project, "--where", "headword ~ kiti", "--select", "id,headword,origin", "--json");

        var row = Assert.Single(rows["rows"]!.AsArray())!;
        var origin = Assert.Single(row["origin"]!.AsArray())!;
        Assert.Equal(proposal, origin["proposal"]!.GetValue<string>());
        Assert.Equal("compose-author-lexical-entry", origin["composer"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(origin["applied"]!.GetValue<string>()));
        var others = RunJson("query", "entries", "--project", _project, "--at", "file:" + _project, "--where", "not (headword ~ kiti) and not origin exists", "--select", "id,origin", "--limit", "1", "--json");
        Assert.All(others["rows"]!.AsArray(), other => Assert.Empty(other!["origin"]!.AsArray()));
    }

    [Fact]
    public void AVerbThatStagesAnOperationDirectlyRecordsItsComposerAndApplyNamesIt()
    {
        var sense = RunJson("query", "senses", "--project", _project, "--at", "file:" + _project, "--where", "gloss exists", "--select", "id", "--limit", "1", "--json")["rows"]!.AsArray()[0]!["id"]!.GetValue<string>();
        Assert.Equal(0, Run("new", "--project", _project, "--draft", "gloss").ExitCode);
        var added = Run("add-set-gloss", "--project", _project, "--draft", "gloss", "--target", sense, "--ws", "en", "--text", "seat");
        Assert.True(added.ExitCode == 0, added.Error + added.Output);

        var id = FinalizeAndApply("gloss");

        var shown = RunJson("show", id, "--project", _project, "--limit", "200", "--json");
        Assert.All(shown["operations"]!.AsArray(), operation => Assert.Equal("add-set-gloss", operation!["composer"]!.GetValue<string>()));
        var listed = RunJson("proposals", "--project", _project, "--applied", "--composer", "unknown", "--json");
        Assert.Empty(listed["proposals"]!.AsArray());
    }
}
