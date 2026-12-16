using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>The one refusal for an Assess that Motif itself could not hold in memory.</summary>
public static class AssessOutOfMemoryRefusal
{
    /// <summary>
    /// Tells the caller nothing is damaged and what cheapens the run: fewer words.
    /// </summary>
    /// <param name="projectPath">The project that was being assessed.</param>
    /// <param name="wordCount">The number of words requested, when the caller named them.</param>
    public static Refusal From(string projectPath, int? wordCount)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["projectPath"] = projectPath,
        };
        if (wordCount is { } words) facts["words"] = words.ToString(CultureInfo.InvariantCulture);
        return new Refusal(RefusalCodes.AssessOutOfMemory, FailureReason.Refused,
            "Assess ran out of memory, and no Assessment was saved. Nothing in the project or the store is damaged. " +
            "Assess fewer words.", facts);
    }
}
