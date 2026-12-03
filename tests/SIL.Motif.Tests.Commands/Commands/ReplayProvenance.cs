using System.Text.Json;
using System.Text.Json.Nodes;

namespace SIL.Motif.Tests.Commands;

/// <summary>Composer provenance without the replay metadata, for comparing how two routes composed the same operations.</summary>
internal static class ReplayProvenance
{
    private static readonly string[] Replay = ["label", "authored", "composeCall", "position"];

    public static JsonNode?[] Without(IEnumerable<JsonElement> provenance) => provenance.Select(entry =>
    {
        var node = JsonNode.Parse(entry.GetRawText())!.AsObject();
        foreach (var name in Replay) node.Remove(name);
        return (JsonNode?)node;
    }).ToArray();
}
