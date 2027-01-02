using System.IO.Pipelines;
using ModelContextProtocol.Protocol;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Trait("MotifTestLevel", "Unit")]
public sealed class ParsimonyToolSurfaceTests
{
    private static readonly string[] ExperimentalTools =
    [
        "motif_start_proposal",
        "motif_finalize_proposal",
        "motif_dry_run",
        "motif_query",
        "motif_parsimony_measures",
        "motif_run_parsimony_measure",
        "motif_parsimony_status",
        "motif_proposal_black",
        "motif_parsimony_record_types",
        "motif_dispose_parsimony_finding",
        "motif_revise_parsimony_disposition",
        "motif_retract_parsimony_disposition",
        "motif_retire_allomorph",
        "motif_edit_adhoc_prohibition",
        "motif_add_phonological_rule",
        "motif_add_natural_class",
        "motif_edit_natural_class",
        "motif_relink_natural_class",
        "motif_edit_affix_slot",
        "motif_edit_affix_template",
        "motif_edit_inflectional_affix",
        "motif_edit_allomorph_condition",
        "motif_order_allomorphs",
        "motif_add_affix_slot",
        "motif_add_affix_template",
    ];

    [Fact]
    public void QueryIsReadOnlyInBothProfiles()
    {
        foreach (var profile in new[] { "default", "parsimony-experimental" })
        {
            var query = Assert.Single(MotifMcpServer.Expose(ToolProfile.Load(ShippedProfile(profile))),
                tool => tool.Name == "motif_query");
            Assert.Equal(AgentClass.Read, query.Tool.Class);
            Assert.True(query.Describe().Annotations!.ReadOnlyHint);
            Assert.False(query.Describe().Annotations!.DestructiveHint);
        }
    }

    [Fact]
    public void ExperimentalProfileExposesOnlyTheNamedParsimonyWorkflowTools()
    {
        var profile = ToolProfile.Load(ShippedProfile("parsimony-experimental"));

        Assert.Equal(ExperimentalTools.Order(StringComparer.Ordinal),
            MotifMcpServer.Expose(profile).Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Contains("experimental", profile.Description!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nothing touches the live project until Apply", profile.Instructions!, StringComparison.Ordinal);
    }

    [Fact]
    public void ExperimentalParsimonyStaysRestrictedWhileDefaultComposesThroughTheBatchTool()
    {
        foreach (var profileName in new[] { "default", "phonology" })
        {
            var tools = MotifMcpServer.Expose(ToolProfile.Load(ShippedProfile(profileName)));

            Assert.DoesNotContain(tools, tool => tool.Name.StartsWith("motif_parsimony", StringComparison.Ordinal));
            Assert.DoesNotContain(tools, tool => tool.Name == "motif_run_parsimony_measure");
            if (profileName == "default")
            {
                Assert.Contains(tools, tool => tool.Name == "motif_compose_batch");
                Assert.Contains(tools, tool => tool.Name == "motif_find_composer");
            }
            else
            {
                Assert.DoesNotContain(tools, tool => tool.Name == "motif_add_affix_slot");
                Assert.DoesNotContain(tools, tool => tool.Name == "motif_add_affix_template");
            }
            Assert.DoesNotContain(tools, tool => tool.Name is "motif_edit_natural_class" or "motif_relink_natural_class");
        }
    }

    [Fact]
    public void ParsimonyDraftToolsStateThatChangesWaitUntilApply()
    {
        var tools = MotifMcpServer.Expose(ToolProfile.Load(ShippedProfile("parsimony-experimental")));

        var dispose = Assert.Single(tools, tool => tool.Name == "motif_dispose_parsimony_finding");
        Assert.Contains("Apply", dispose.Description, StringComparison.Ordinal);
        Assert.Contains("Draft", dispose.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void ExperimentalProfileStagesDispositionRevisionsAndRetractionsWithoutApply()
    {
        var tools = MotifMcpServer.Expose(ToolProfile.Load(ShippedProfile("parsimony-experimental")));

        foreach (var name in new[]
                 { "motif_revise_parsimony_disposition", "motif_retract_parsimony_disposition" })
        {
            var tool = Assert.Single(tools, candidate => candidate.Name == name);
            Assert.Equal(AgentClass.Draft, tool.Tool.Class);
            Assert.False(tool.Describe().Annotations!.ReadOnlyHint);
            Assert.Matches(@"\bAppl(y|ies)\b", tool.Description);
        }

        Assert.DoesNotContain(tools, tool => tool.Name.Contains("apply", StringComparison.Ordinal));
        Assert.DoesNotContain(tools, tool => tool.Name.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public void ExperimentalProfileStagesAdhocEditsWithAnExplicitCurrentValue()
    {
        var tools = MotifMcpServer.Expose(ToolProfile.Load(ShippedProfile("parsimony-experimental")));
        var edit = Assert.Single(tools, tool => tool.Name == "motif_edit_adhoc_prohibition");

        Assert.Equal(AgentClass.Draft, edit.Tool.Class);
        Assert.False(edit.Describe().Annotations!.ReadOnlyHint);
        Assert.Contains("Nothing touches the live project until Apply", edit.Description, StringComparison.Ordinal);
        Assert.Contains("expected_disabled", edit.Tool.ArgumentNames);
        Assert.Contains("disabled", edit.Tool.ArgumentNames);
        Assert.DoesNotContain(tools, tool => tool.Name.Contains("apply", StringComparison.Ordinal));
    }

    [Fact]
    public void ExperimentalProfileStagesTypedMorphotacticsEditsForHumanReview()
    {
        var tools = MotifMcpServer.Expose(ToolProfile.Load(ShippedProfile("parsimony-experimental")));
        var expectedArguments = new Dictionary<string, string[]>
        {
            ["motif_add_affix_slot"] = ["draft", "category", "name", "ws", "optional", "assignments", "copy_assignments_from"],
            ["motif_add_affix_template"] =
                ["draft", "category", "name", "ws", "prefix_slots", "suffix_slots", "final"],
            ["motif_edit_affix_slot"] =
                ["draft", "target", "expected_optional", "optional", "writing_system", "expected_name", "name"],
            ["motif_edit_affix_template"] =
                ["draft", "target", "expected_prefix_slots", "prefix_slots", "expected_suffix_slots", "suffix_slots", "writing_system", "expected_name", "name"],
            ["motif_edit_inflectional_affix"] = ["draft", "target", "expected_slots", "slots"],
            ["motif_edit_allomorph_condition"] =
                ["draft", "target", "field", "expected_environments", "environments"],
            ["motif_order_allomorphs"] = ["draft", "target", "expected_alternates", "alternates"],
            ["motif_edit_natural_class"] =
                ["draft", "target", "expected_members", "members", "writing_system", "expected_name", "name", "expected_abbreviation", "abbreviation"],
            ["motif_relink_natural_class"] =
                ["draft", "source", "replacement", "replacement_creation_operation", "environments", "rule_contexts"],
        };

        foreach (var (name, arguments) in expectedArguments)
        {
            var tool = Assert.Single(tools, candidate => candidate.Name == name);
            Assert.Equal(AgentClass.Draft, tool.Tool.Class);
            Assert.False(tool.Describe().Annotations!.ReadOnlyHint);
            Assert.Matches(@"\bAppl(y|ies)\b", tool.Description);
            Assert.Equal(arguments.Append("project").Append("guide"), tool.Tool.ArgumentNames);
        }

        Assert.DoesNotContain(tools, tool => tool.Name.Contains("apply", StringComparison.Ordinal));
    }

    [Fact]
    public void OptionalExactPreservesEmptyAndWhitespaceExpectedName()
    {
        var empty = new ToolArgs(new JsonObject { ["expected_name"] = "" }, ["expected_name"]);
        Assert.Null(empty.Optional("expected_name"));
        Assert.Equal("", empty.OptionalExact("expected_name"));

        var spaces = new ToolArgs(new JsonObject { ["expected_name"] = "  " }, ["expected_name"]);
        Assert.Null(spaces.Optional("expected_name"));
        Assert.Equal("  ", spaces.OptionalExact("expected_name"));

        var missing = new ToolArgs(new JsonObject(), ["expected_name"]);
        Assert.Null(missing.OptionalExact("expected_name"));
    }

    private static string ShippedProfile(string name) =>
        Path.Combine(AppContext.BaseDirectory, "profiles", name + ".json");
}
