using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Tests.Parser;
using SIL.LCModel;
using Xunit;

namespace SIL.Motif.Tests.Samples;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class SampleBuilderInfixTests
{
    [Fact]
    public async Task BuilderWritesInfixMorphTypeAndPositionEnvironment()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);

        try
        {
            var fixture = await WriteInfixSampleAsync(root);
            var tokens = fixture.Tokens;
            using var schema = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(RepositoryRoot(), "samples", "sample.schema.json")));
            using var sample = JsonDocument.Parse(await File.ReadAllTextAsync(fixture.SamplePath));
            SampleJsonSchemaValidator.AssertValid(sample.RootElement, schema.RootElement);
            using var output = await BuildAsync(root, fixture.SamplePath);
            using var cache = new FwDataProjectLoader().LoadScratchCopy(
                output.RootElement.GetProperty("projectPath").GetString()!);

            var entry = cache.LangProject.LexDbOA.Entries.Single(candidate =>
                candidate.LexemeFormOA is IMoAffixAllomorph form &&
                form.Form.get_String(cache.DefaultVernWs).Text == tokens.InfixForm);
            var allomorph = Assert.IsAssignableFrom<IMoAffixAllomorph>(entry.LexemeFormOA);
            Assert.Equal(MoMorphTypeTags.kguidMorphInfix, allomorph.MorphTypeRA!.Guid);
            Assert.Equal(tokens.InfixEnvironmentRepresentation, allomorph.PositionRS.Single().StringRepresentation.Text);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    internal async Task InfixSampleWordParsesThroughMotifAssess()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);

        try
        {
            var fixture = await WriteInfixSampleAsync(root);
            var tokens = fixture.Tokens;
            using var output = await BuildAsync(root, fixture.SamplePath);
            var projectPath = output.RootElement.GetProperty("projectPath").GetString()!;
            var text = Assert.Single(output.RootElement.GetProperty("texts").EnumerateArray());
            var workerRoot = Path.Combine(root, "worker-root");
            var selection = new SelectionRequest(AllWordforms: false,
                TextIds: [Guid.Parse(text.GetProperty("guid").GetString()!)],
                Words: [], RetryFailed: false, RetryWorkOver: null);
            var result = await Task.Run(() =>
                AssessCommand.Assess(new AssessRequest(projectPath, selection, NoBackground: true),
                    workerRoot, onProgress: null, CancellationToken.None));

            Assert.True(result.Succeeded, result.Refusal?.Message);
            var word = Assert.Single(result.Value!.Words);
            Assert.Equal(tokens.InfixResult, word.Word);
            Assert.Equal("analysed", word.Outcome);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    private static async Task<WrittenFixture> WriteInfixSampleAsync(string root)
    {
        var runtime = RuntimeSampleProjectFixture.Create("runtime-infix");
        var sample = runtime.Sample;
        var tokens = runtime.Tokens;
        sample.AffixSlots.Add(new(tokens.InfixSlotId, tokens.InfixSlotName, tokens.VerbId, Optional: true));
        var templateIndex = sample.AffixTemplates.FindIndex(template => template.Id == tokens.VerbTemplateId);
        sample.AffixTemplates[templateIndex] = sample.AffixTemplates[templateIndex] with
            { PrefixSlots = [tokens.InfixSlotId] };
        sample.Environments.Add(new(tokens.InfixEnvironmentId, tokens.Id + " initial position",
            tokens.InfixEnvironmentRepresentation));
        sample.Affixes.Add(new(tokens.Id + "-infix-affix", tokens.VerbId, [tokens.InfixSlotId],
            tokens.Id + " infix", [new(tokens.Id + "-infix-form", tokens.InfixForm,
                MorphType: "infix", PositionEnvironment: tokens.InfixEnvironmentId)]));
        sample.Texts = [new(tokens.TextId, tokens.TextTitle, [tokens.InfixResult])];
        var samplePath = Path.Combine(root, "infix-sample.json");
        await RuntimeSampleProjectFixture.WriteSampleAsync(samplePath, sample);
        return new WrittenFixture(samplePath, tokens);
    }

    private static async Task<JsonDocument> BuildAsync(string root, string samplePath)
    {
        var builder = Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects");
        var start = new ProcessStartInfo(builder) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(samplePath);
        start.ArgumentList.Add(Path.Combine(root, "output"));
        return ParseProcessResult(await RunAsync(start));
    }

    private static JsonDocument ParseProcessResult(CliProcessResult result)
    {
        Assert.True(result.ExitCode == 0, result.Error);
        return JsonDocument.Parse(result.Output);
    }

    private static Task<CliProcessResult> RunAsync(ProcessStartInfo start) =>
        TestChildren.RunAsync(start, TestChildren.CliDeadline);

    private static string NewRoot() => Path.Combine(TestTempDirectory.RunRoot,
        "SampleBuilderInfix", Guid.NewGuid().ToString("N"));

    private static string RepositoryRoot() => Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));

    private static void DeleteDirectory(string root)
    {
        if (Directory.Exists(root))
        {
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
        }
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record WrittenFixture(string SamplePath, RuntimeSampleTokens Tokens);
}

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
[Trait("MotifTestLevel", "System")]
public sealed class RealParserSampleBuilderInfixTests
{
    [RealParserFact]
    public Task InfixSampleWordParsesThroughMotifAssess() =>
        new SampleBuilderInfixTests().InfixSampleWordParsesThroughMotifAssess();
}
