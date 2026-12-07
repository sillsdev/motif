using System.Globalization;
using System.Text.Json;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// What <c>pangloss parse --rule-costs=N</c> reports about one word: the work it reserved in total and the grammar
/// objects that reserved the most. Every number is the parser's own.
/// </summary>
/// <param name="TopObjects">How many objects the parser was asked to list.</param>
/// <param name="ObjectCount">How many objects reserved any work; this can exceed the rows listed.</param>
/// <param name="WorkSteps">The word's total work.</param>
/// <param name="AttributedWorkSteps">The work reserved inside grammar objects, over every object and not only the listed ones.</param>
/// <param name="UnattributedWorkSteps">The remainder outside any object, such as segmentation and search orchestration.</param>
/// <param name="Stopped">The parse was capped, timed out or had an invalid shape.</param>
/// <param name="Reproducible">False for a timed-out parse, whose figures depend on how fast this computer ran.</param>
/// <param name="Objects">The costliest objects, most work first.</param>
public sealed record PanGlossRuleCosts(
    int TopObjects, int ObjectCount, long WorkSteps, long AttributedWorkSteps, long UnattributedWorkSteps,
    bool Stopped, bool Reproducible, IReadOnlyList<PanGlossRuleCost> Objects)
{
    private const string Prefix = "ruleCosts:\t";

    /// <summary>Reads the <c>ruleCosts:</c> line of a parse's output, or says why it is missing or malformed.</summary>
    public static bool TryRead(string output, out PanGlossRuleCosts? costs, out string error)
    {
        costs = null;
        var line = output.Split('\n').Select(item => item.TrimEnd('\r'))
            .FirstOrDefault(item => item.StartsWith(Prefix, StringComparison.Ordinal));
        if (line is null)
        {
            error = "The parser's output has no ruleCosts line.";
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(line[Prefix.Length..]);
            var root = document.RootElement;
            var objects = root.GetProperty("objects").EnumerateArray().Select(item => new PanGlossRuleCost(
                item.GetProperty("kind").GetString() ?? string.Empty,
                item.GetProperty("key").GetString() ?? string.Empty,
                item.GetProperty("label").GetString() ?? string.Empty,
                item.TryGetProperty("stratum", out var stratum) ? stratum.GetString() : null,
                item.GetProperty("direction").GetString() ?? string.Empty,
                item.GetProperty("work_steps").GetInt64(),
                item.GetProperty("attempts").GetInt64(),
                item.GetProperty("outputs").GetInt64())).ToArray();
            costs = new PanGlossRuleCosts(
                root.GetProperty("topN").GetInt32(), root.GetProperty("objectCount").GetInt32(),
                root.GetProperty("workSteps").GetInt64(), root.GetProperty("attributedWorkSteps").GetInt64(),
                root.GetProperty("unattributedWorkSteps").GetInt64(), root.GetProperty("stopped").GetBoolean(),
                root.GetProperty("reproducible").GetBoolean(), objects);
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException
                                              or FormatException)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"The ruleCosts line is not the expected document: {exception.Message}");
            return false;
        }
    }
}

/// <summary>The work one grammar object reserved for one word in one stratum and direction.</summary>
/// <param name="Kind">The parser's kind: <c>morphRule</c>, <c>phonRule</c>, <c>lexEntry</c>, <c>rootIndex</c>, <c>guesser</c>, <c>overlay</c> or <c>parser</c>.</param>
/// <param name="Key">The durable identity the parser's stats use.</param>
/// <param name="Label">The name the grammar gives the object.</param>
/// <param name="Stratum">The stratum the object ran in, when the parser names one.</param>
/// <param name="Direction">The direction the parser used the object in.</param>
/// <param name="WorkSteps">The work this object reserved.</param>
/// <param name="Attempts">How many times it was tried.</param>
/// <param name="Outputs">How many attempts produced something.</param>
public sealed record PanGlossRuleCost(
    string Kind, string Key, string Label, string? Stratum, string Direction, long WorkSteps, long Attempts, long Outputs);
