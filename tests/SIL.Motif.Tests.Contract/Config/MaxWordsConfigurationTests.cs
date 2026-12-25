using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

[Trait("MotifTestLevel", "Unit")]
public sealed class MaxWordsConfigurationTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-maxwords-cfg-");

    public MaxWordsConfigurationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private ProjectLocator Project(string name = "Sample.fwdata")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, string.Empty);
        return new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
    }

    [Fact]
    public void AbsentSettingDefaultsToOneThousand()
    {
        var config = new ProjectConfigurationReader().Read(Project());
        Assert.Null(config.MaxWords);
        Assert.Equal(new MaxWordsLimit(1000), config.EffectiveMaxWords);
    }

    [Fact]
    public void PositiveIntegerRoundTrips()
    {
        var parsed = ProjectConfigurationFile.Parse("[parser]\nmax-words = 500\n", "sample.motif.toml");
        Assert.Equal(new MaxWordsLimit(500), parsed.MaxWords);
        Assert.Equal(new MaxWordsLimit(500), parsed.EffectiveMaxWords);

        var rendered = ProjectConfigurationFile.Render(parsed);
        Assert.Contains("max-words = 500", rendered, StringComparison.Ordinal);
        Assert.Equal(new MaxWordsLimit(500), ProjectConfigurationFile.Parse(rendered, "sample.motif.toml").MaxWords);
    }

    [Theory]
    [InlineData("[parser]\nmax-words = all\n")]
    [InlineData("[parser]\nmax-words = \"all\"\n")]
    public void AllSettingRoundTrips(string toml)
    {
        var parsed = ProjectConfigurationFile.Parse(toml, "sample.motif.toml");
        Assert.Equal(MaxWordsLimit.All, parsed.MaxWords);
        Assert.True(parsed.EffectiveMaxWords.IsAll);

        var rendered = ProjectConfigurationFile.Render(parsed);
        Assert.Contains("max-words = all", rendered, StringComparison.Ordinal);
        Assert.True(ProjectConfigurationFile.Parse(rendered, "sample.motif.toml").EffectiveMaxWords.IsAll);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("\"500\"")]
    public void InvalidMaxWordsValuesAreRefused(string raw)
    {
        var ex = Assert.Throws<ProjectConfigurationException>(() =>
            ProjectConfigurationFile.Parse($"[parser]\nmax-words = {raw}\n", "sample.motif.toml"));
        Assert.Contains("max-words", ex.Message, StringComparison.Ordinal);
        Assert.Contains("line 2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateMaxWordsKeyIsRefused()
    {
        Assert.Throws<ProjectConfigurationException>(() =>
            ProjectConfigurationFile.Parse("[parser]\nmax-words = 10\nmax-words = 20\n", "sample.motif.toml"));
    }

    [Fact]
    public void MaxWordsLimitJsonConverterHandlesNumberAndAll()
    {
        Assert.Equal("500", JsonSerializer.Serialize(new MaxWordsLimit(500)));
        Assert.Equal("\"all\"", JsonSerializer.Serialize(MaxWordsLimit.All));
        Assert.Equal(new MaxWordsLimit(250), JsonSerializer.Deserialize<MaxWordsLimit>("250"));
        Assert.Equal(MaxWordsLimit.All, JsonSerializer.Deserialize<MaxWordsLimit>("\"all\""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MaxWordsLimit>("0"));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MaxWordsLimit>("\"nope\""));
    }
}
