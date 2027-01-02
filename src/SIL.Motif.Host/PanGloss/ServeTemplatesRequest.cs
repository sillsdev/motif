using System.Text.Json;

namespace SIL.Motif.Host.PanGloss;

/// <summary>The <c>templates</c> op of <c>pangloss serve</c>: compiled templates, slots, and affix rules, as one protocol line.</summary>
public static class ServeTemplatesRequest
{
    /// <summary>The protocol line for the request with the given id, without its newline.</summary>
    public static string ToLine(string id, bool includeDerivation = true) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = id,
            ["op"] = "templates",
            ["includeDerivation"] = includeDerivation,
        });
}
