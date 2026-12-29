using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Parsimony.SameShapes;

namespace SIL.Motif.Contract.Review;

/// <summary>One group of same-shape added objects that one rule may cover.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record SameShapeGroupRow(
    [property: JsonRequired] string ShapeKey,
    [property: JsonRequired] int Count,
    [property: JsonRequired] IReadOnlyList<string> SampleObjectIds) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (string.IsNullOrEmpty(ShapeKey) || Count < 0 || SampleObjectIds is null || SampleObjectIds.Any(id => id is null))
            throw new JsonException("Invalid SameShapeGroupRow.");
    }
}

/// <summary>The groups of same-shape variants a Proposal adds (ADR 0022). A hint only: it holds nothing.</summary>
/// <remarks>Stored reports may carry members this type does not have, so unknown members are not refused here.</remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record SameShapeSummary(
    [property: JsonRequired] int Threshold,
    [property: JsonRequired] int ShapesEvaluated,
    [property: JsonRequired] IReadOnlyList<SameShapeGroupRow> Groups) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>Groups the added shapes; cost is O(added objects) by hashing.</summary>
    public static SameShapeSummary Create(IReadOnlyList<AddedObjectShape> shapes)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        var rows = SameShapeGroups.Find(shapes)
            .Select(group => new SameShapeGroupRow(group.ShapeKey, group.Count, [.. group.ObjectIds.Take(5)])).ToArray();
        return new SameShapeSummary(SameShapeGroups.Threshold, shapes.Count, rows);
    }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Threshold < 1 || ShapesEvaluated < 0 || Groups is null || Groups.Any(group => group is null))
            throw new JsonException("Invalid SameShapeSummary.");
    }
}
