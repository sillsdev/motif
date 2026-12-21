using SIL.Motif.Host;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Apply and review rows name the composer that made each change, and the applied record keeps it.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ComposerOnEffectsCliTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-composer-effects-");
    private readonly string _project;

    public ComposerOnEffectsCliTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        using var scratch = pristine.NewScratch();
        _project = scratch.ProjectId.Path;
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

    private SIL.Motif.Contract.Responses.DryRunProjection? _dryRun;

    private string AppliedTwoVerbProposal(out JsonNode applied)
    {
        const string draft = "two-verbs";
        var created = Run("new", "--project", _project, "--draft", draft);
        Assert.True(created.ExitCode == 0, created.Error + created.Output);
        const string marker = "proposalId: ";
        var draftId = created.Output[(created.Output.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].Trim();
        var intents = Path.Combine(_root, "intents.json");
        File.WriteAllText(intents, """
            {"intents":[
              {"verb":"compose-author-phoneme","as":"ph","intent":{"name":"o","representations":["o"]}},
              {"verb":"compose-author-natural-class","intent":{"name":"back","abbreviation":"B","members":["@ph:phonemes"]}}
            ]}
            """);
        var composed = Run("compose-batch", "--project", _project, "--draft", draft, "--intents", intents);
        Assert.True(composed.ExitCode == 0, composed.Error + composed.Output);
        Assert.Equal(0, Run("label", "--project", _project, "--draft", draft, "Two verbs").ExitCode);
        Assert.Equal(0, Run("proposal", "rationale", draftId, "--project", _project, "--text", "Two verbs made these.").ExitCode);
        DraftRationale.EnsureBlack(_project, "1.0", draft);
        var finalized = Run("finalize", "--project", _project, "--draft", draft);
        Assert.True(finalized.ExitCode == 0, finalized.Error + finalized.Output);
        var id = draftId;
        var dryRun = DryRunJobRunner.Run(_project, "1.0", id);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        _dryRun = dryRun.Value;
        applied = RunJson("apply", "--proposal", id, "--project", _project, "--force", "--json")["receipt"]!;
        return id;
    }

    [Fact]
    public void EachEffectRowNamesItsComposerAndTheCountsSumToTheEffectCount()
    {
        AppliedTwoVerbProposal(out var applied);

        var effects = applied["effects"]!.AsArray();
        var composers = effects.Select(effect => effect!["composer"]?.GetValue<string>()).ToArray();
        Assert.Contains("compose-author-phoneme", composers);
        Assert.Contains("compose-author-natural-class", composers);
        Assert.All(effects, effect => Assert.NotEmpty(effect!["operationIds"]!.AsArray()));
        var byComposer = applied["effectsSummary"]!["byComposer"]!.AsObject();
        Assert.True(byComposer.Count >= 2);
        Assert.Equal(effects.Count, byComposer.Sum(pair => pair.Value!.GetValue<int>()));
        Assert.Equal(applied["effectsSummary"]!["effectCount"]!.GetValue<int>(), effects.Count);
    }

    [Fact]
    public void TheEffectDigestIsTheSameForTheDryRunAndTheApplyThatNameComposers()
    {
        AppliedTwoVerbProposal(out var applied);

        Assert.Equal(_dryRun!.EffectDigest, applied["effectDigest"]!.GetValue<string>());
        var named = _dryRun.Effects.Where(effect => effect.Composer is not null)
            .Select(effect => (effect.CanonicalId, effect.Field, effect.Composer)).ToHashSet();
        Assert.NotEmpty(named);
        Assert.All(applied["effects"]!.AsArray().Where(effect => effect!["composer"] is not null), effect =>
            Assert.Contains((effect!["canonicalId"]!.GetValue<string>(), effect["field"]!.GetValue<string>(),
                effect["composer"]!.GetValue<string>()), named));
    }

    [Fact]
    public void AppliedProposalsAreListedByComposerWithTheObjectsTheyChanged()
    {
        var id = AppliedTwoVerbProposal(out var applied);
        var phoneme = applied["effects"]!.AsArray().First(effect => effect!["composer"]!.GetValue<string>() == "compose-author-phoneme")!;
        var verb = phoneme["composer"]!.GetValue<string>();

        var listed = RunJson("proposals", "--project", _project, "--applied", "--composer", verb, "--json");

        var card = Assert.Single(listed["proposals"]!.AsArray())!;
        Assert.Equal(id, card["proposalId"]!.GetValue<string>());
        var row = Assert.Single(card["appliedComposers"]!.AsArray())!;
        Assert.Equal(verb, row["composer"]!.GetValue<string>());
        Assert.Contains(phoneme["canonicalId"]!.GetValue<string>(), row["objectIds"]!.AsArray().Select(item => item!.GetValue<string>()));

        var unused = RunJson("proposals", "--project", _project, "--applied", "--composer", "compose-author-environment", "--json");
        Assert.Empty(unused["proposals"]!.AsArray());

        var all = RunJson("proposals", "--project", _project, "--applied", "--json");
        Assert.True(Assert.Single(all["proposals"]!.AsArray())!["appliedComposers"]!.AsArray().Count >= 2);
    }

    [Fact]
    public void ShowNamesTheComposerOfEachOperationAfterApplyAndTheRecordKeepsIt()
    {
        var id = AppliedTwoVerbProposal(out _);

        var shown = RunJson("show", id, "--project", _project, "--limit", "200", "--json");

        Assert.All(shown["operations"]!.AsArray(), operation => Assert.NotNull(operation!["composer"]));
        Assert.True(shown["appliedRecord"]!["composers"]!.AsArray().Count >= 2);
    }

    [Fact]
    public void AReceiptRecordedBeforeComposersWereKeptReadsAsUnknown()
    {
        var id = AppliedTwoVerbProposal(out _);
        using (var database = ProjectMotifDatabase.Open(_project))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Receipts SET ReceiptJson = json_remove(ReceiptJson, '$.Composers') WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var unknown = RunJson("proposals", "--project", _project, "--composer", "unknown", "--json");
        var card = Assert.Single(unknown["proposals"]!.AsArray())!;
        Assert.Equal("unknown", Assert.Single(card["appliedComposers"]!.AsArray())!["composer"]!.GetValue<string>());
        Assert.Empty(RunJson("show", id, "--project", _project, "--limit", "200", "--json")["appliedRecord"]!["composers"]!.AsArray());
    }

    [Fact]
    public void AnUnknownComposerVerbIsRefusedAndTheRefusalListsTheValidNames()
    {
        var refused = Run("proposals", "--project", _project, "--composer", "AuthorPhoneme", "--json");

        Assert.NotEqual(0, refused.ExitCode);
        var text = refused.Error + refused.Output;
        Assert.Contains("proposal.unknown-composer", text, StringComparison.Ordinal);
        Assert.Contains("compose-author-phoneme", text, StringComparison.Ordinal);
        Assert.Contains("import", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryNamedComposerVerbIsACatalogVerb()
    {
        Assert.All(SIL.Motif.Commands.ComposerVerbNames.Known.Where(verb => verb != "unknown"),
            verb => Assert.True(SIL.Motif.Commands.ComposerVerbNames.InCatalog(verb), verb));
    }

    [Fact]
    public void CommandsThatNameAnAppliedListRefuseAConflictingStatus()
    {
        var refused = Run("proposals", "--project", _project, "--composer", "compose-author-phoneme", "--status", "rejected", "--json");

        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("proposal.applied-status-conflict", refused.Error + refused.Output, StringComparison.Ordinal);
    }
}
