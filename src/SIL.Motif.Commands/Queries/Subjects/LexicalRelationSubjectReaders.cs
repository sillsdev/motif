using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Reads lexical relation types (<see cref="ILexRefType"/>) and lexical relation links (<see cref="ILexReference"/>) as subject rows; it never writes.</summary>
public sealed class LexicalRelationSubjectReaders(LcmCache cache)
{
    /// <summary>One row per <see cref="ILexRefType"/> in <c>LexDbOA.ReferencesOA</c>.</summary>
    public IEnumerable<SubjectRow> Types(IReadOnlySet<string> needed)
    {
        foreach (var type in LexicalRelationMapping.AllTypes(cache).OrderBy(item => Name(item.Name) ?? "", StringComparer.Ordinal).ThenBy(item => item.Guid))
        {
            var id = Id(type);
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["id"] = id };
            if (needed.Contains("name")) values["name"] = Name(type.Name);
            if (needed.Contains("abbreviation")) values["abbreviation"] = Name(type.Abbreviation);
            if (needed.Contains("reverse-name")) values["reverse-name"] = Name(type.ReverseName);
            if (needed.Contains("reverse-abbreviation")) values["reverse-abbreviation"] = Name(type.ReverseAbbreviation);
            if (needed.Contains("mapping-type")) values["mapping-type"] = LexicalRelationMapping.Name(type.MappingType);
            if (needed.Contains("target-kind")) values["target-kind"] = LexicalRelationMapping.TargetKind(type.MappingType);
            if (needed.Contains("directed")) values["directed"] = LexicalRelationMapping.IsDirected(type.MappingType);
            if (needed.Contains("count")) values["count"] = type.MembersOC.Count;
            if (needed.Contains("guid")) values["guid"] = type.Guid.ToString();
            yield return new SubjectRow(id, values);
        }
    }

    /// <summary>One row per <see cref="ILexReference"/> owned by any <see cref="ILexRefType"/> in <c>LexDbOA.ReferencesOA</c>.</summary>
    public IEnumerable<SubjectRow> Relations(IReadOnlySet<string> needed)
    {
        var pairs = new List<(ILexRefType Type, ILexReference Reference)>();
        foreach (var type in LexicalRelationMapping.AllTypes(cache))
            foreach (var member in type.MembersOC)
                pairs.Add((type, member));

        foreach (var (type, reference) in pairs
                     .OrderBy(pair => Name(pair.Type.Name) ?? "", StringComparer.Ordinal)
                     .ThenBy(pair => pair.Reference.Guid))
        {
            var id = Id(reference);
            var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["id"] = id };
            if (needed.Contains("type-id")) values["type-id"] = Id(type);
            if (needed.Contains("type")) values["type"] = Name(type.Name);
            if (needed.Contains("type-abbreviation")) values["type-abbreviation"] = Name(type.Abbreviation);
            if (needed.Contains("reverse-name")) values["reverse-name"] = Name(type.ReverseName);
            if (needed.Contains("mapping-type")) values["mapping-type"] = LexicalRelationMapping.Name(type.MappingType);
            if (needed.Contains("directed")) values["directed"] = LexicalRelationMapping.IsDirected(type.MappingType);
            if (needed.Contains("targets"))
                values["targets"] = new JsonArray([.. reference.TargetsRS.Select(target => (JsonNode?)Id(target))]);
            if (needed.Contains("target-labels"))
                values["target-labels"] = new JsonArray([.. reference.TargetsRS.Select(target => (JsonNode?)LexicalRelationMapping.DescribeTarget(target))]);
            if (needed.Contains("target-count")) values["target-count"] = reference.TargetsRS.Count;
            if (needed.Contains("comment")) values["comment"] = Name(reference.Comment);
            if (needed.Contains("members"))
                values["members"] = new JsonArray([.. reference.TargetsRS.Select(target => (JsonNode)MemberJson(target))]);
            if (needed.Contains("guid")) values["guid"] = reference.Guid.ToString();
            yield return new SubjectRow(id, values);
        }
    }

    private static JsonObject MemberJson(ICmObject target)
    {
        var obj = new JsonObject
        {
            ["id"] = Id(target),
            ["kind"] = target is ILexSense ? "sense" : target is ILexEntry ? "entry" : target.ClassName,
            ["label"] = LexicalRelationMapping.DescribeTarget(target),
        };
        obj["entry"] = target switch
        {
            ILexSense sense when sense.Entry is { } entry => Id(entry),
            ILexEntry entry => Id(entry),
            _ => null,
        };
        return obj;
    }

    private static string Id(ICmObject item) => CanonicalId.FromGuid(item.Guid).Value;

    private static string? Name(SIL.LCModel.IMultiAccessorBase accessor) =>
        accessor.BestAnalysisAlternative?.Text is { Length: > 0 } text ? text : null;
}
