using SIL.Motif.Host;
using System;
using System.IO;
using System.Reflection;
using SIL.Motif.Commands.Catalog;
using System.Text.Json.Serialization;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class InflectionClassEditorCliTests
{
    [Theory]
    [InlineData("compose-edit-part-of-speech-inflection-class-default")]
    [InlineData("compose-edit-affix-inflection-classes")]
    [InlineData("compose-edit-stem-allomorph-stem-name")]
    [InlineData("compose-edit-stem-inflection-class")]
    public void EditorVerbsRemainDraftCommandsButAreNotAgentToolsAndReachCliUsage(string verb)
    {
        var descriptor = Assert.Single(CommandCatalog.All, command => command.Name == verb);
        Assert.Equal(CommandSurface.Released, descriptor.Surface);
        Assert.Equal(AgentClass.Draft, descriptor.Agent);
        Assert.False(descriptor.ExposeAsAgentTool);
        Assert.False(descriptor.IsAgentTool);

        Assert.NotNull(typeof(CommandDescriptor).GetProperty(nameof(CommandDescriptor.ExposeAsAgentTool))?
            .GetCustomAttribute<JsonIgnoreAttribute>());

        var root = MachineScope.Scratch("motif-inflection-editor-cli", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var result = CliInProcess.Run(root, null, true, verb);
            Assert.Equal(1, result.ExitCode);
            Assert.Empty(result.Output);
            Assert.Contains($"Usage: motif {verb}", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("compose-edit-compound-rule")]
    [InlineData("compose-set-no-default-compounding")]
    [InlineData("compose-set-max-roots")]
    [InlineData("compose-set-active-parser")]
    [InlineData("compose-set-affix-max-apps")]
    [InlineData("compose-set-not-on-clitics")]
    [InlineData("compose-set-character-class")]
    [InlineData("compose-author-circumfix")]
    [InlineData("compose-add-morphosyntax-analysis")]
    [InlineData("compose-set-entry-do-not-parse")]
    [InlineData("compose-rewrite-lexeme-form")]
    [InlineData("compose-edit-definition")]
    [InlineData("compose-edit-gloss")]
    [InlineData("compose-edit-lexical-note")]
    public void EditorVerbsThatAreDraftAgentToolsStillReachCliUsage(string verb)
    {
        var descriptor = Assert.Single(CommandCatalog.All, command => command.Name == verb);
        Assert.Equal(CommandSurface.Released, descriptor.Surface);
        Assert.Equal(AgentClass.Draft, descriptor.Agent);
        Assert.True(descriptor.ExposeAsAgentTool);
        Assert.True(descriptor.IsAgentTool);

        var root = MachineScope.Scratch("motif-inflection-editor-cli", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var result = CliInProcess.Run(root, null, true, verb);
            Assert.Equal(1, result.ExitCode);
            Assert.Empty(result.Output);
            Assert.Contains($"Usage: motif {verb}", result.Error, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExistingDraftCommandsKeepDefaultAgentExposure()
    {
        var descriptor = new CommandDescriptor("existing", typeof(string), typeof(string),
            CommandSurface.Released, AgentClass.Draft);

        Assert.True(descriptor.ExposeAsAgentTool);
        Assert.True(descriptor.IsAgentTool);
    }
}
