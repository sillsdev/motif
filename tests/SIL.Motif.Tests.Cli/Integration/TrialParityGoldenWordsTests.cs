using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli.Integration;

public sealed class TrialParityGoldenWordsTests
{
    private static readonly string[] WordKeys = ["words", "submittedForm", "form"];

    [Fact]
    public void EveryWordInTheParityGoldensBelongsToTheFixtureThatMadeThem()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tests", "SIL.Motif.Tests.Cli", "Golden", "trial-parity"));
        var allowed = new[] { "plain", "many" }.SelectMany(name => TrialGateParityRecorder.Forms(name).Select(form => form.Form)).Concat(["approved", "incomplete", "reference"]).ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToArray();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            try { Collect(JsonDocument.Parse(text).RootElement, found); }
            catch (JsonException)
            {
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    try { Collect(JsonDocument.Parse(line).RootElement, found); }
                    catch (JsonException) { }
            }
        }
        Assert.NotEmpty(found);
        Assert.Empty(found.Where(word => !allowed.Contains(word)).Order(StringComparer.Ordinal));
    }

    private static void Collect(JsonElement element, HashSet<string> found)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (WordKeys.Contains(property.Name, StringComparer.Ordinal))
                {
                    if (property.Value.ValueKind == JsonValueKind.String) found.Add(property.Value.GetString()!);
                    else if (property.Value.ValueKind == JsonValueKind.Array)
                        foreach (var item in property.Value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String))
                            found.Add(item.GetString()!);
                }
                Collect(property.Value, found);
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) Collect(item, found);
    }
}
