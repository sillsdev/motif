using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Grammar;

namespace SIL.Motif.Tests.Mcp;

/// <summary>Reads one kind of grammar object from an open project as the <c>grammar read</c> JSON answer.</summary>
internal static class GrammarReadSupport
{
    public static JsonObject Read(LcmCache cache, GrammarReadKind kind, string? query = null, string? exact = null,
        string? id = null, int offset = 0, int limit = 25) =>
        (JsonObject)ProjectionJson.ToNode(GrammarReadProjectionBuilder.Build(cache,
            new GrammarReadRequest("project", kind, id, query, offset == 0 ? null : ResultPaging.Cursor(offset), limit, exact)))!;

    public static string Id(ICmObject target) => CanonicalId.FromGuid(target.Guid).Value;
}
