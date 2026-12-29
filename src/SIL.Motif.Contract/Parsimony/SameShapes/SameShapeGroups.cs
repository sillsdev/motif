namespace SIL.Motif.Contract.Parsimony.SameShapes;

/// <summary>One variant a package adds, reduced to what decides its shape.</summary>
/// <param name="ObjectId">The id the package gives the added object, or the variant entry id; used to name members.</param>
/// <param name="VariantTypeId">The variant type.</param>
/// <param name="EnvironmentIds">The environments the variant is conditioned by.</param>
/// <param name="FeatureIds">The features it carries.</param>
/// <param name="Correspondence">How its form differs from its main form.</param>
public sealed record AddedObjectShape(string ObjectId, string VariantTypeId, IReadOnlyList<string> EnvironmentIds,
    IReadOnlyList<string> FeatureIds, StringCorrespondence Correspondence)
{
    /// <summary>The same-shape key: variant type, environments, features and string correspondence.</summary>
    public string Key =>
        $"variant|{VariantTypeId}|env:{string.Join(',', EnvironmentIds.Order(StringComparer.Ordinal))}" +
        $"|feat:{string.Join(',', FeatureIds.Order(StringComparer.Ordinal))}|{Correspondence.Key}";
}

/// <summary>Objects of one shape added by one package.</summary>
/// <param name="ShapeKey">The shared shape key.</param>
/// <param name="ObjectIds">The members, in package order.</param>
public sealed record SameShapeGroup(string ShapeKey, IReadOnlyList<string> ObjectIds)
{
    /// <summary>The number of members.</summary>
    public int Count => ObjectIds.Count;
}

/// <summary>Groups added objects by shape and finds the groups big enough that one rule may cover them.</summary>
public static class SameShapeGroups
{
    /// <summary>The smallest group reported as one that a rule may cover.</summary>
    public const int Threshold = 5;

    /// <summary>All groups of <paramref name="threshold"/> or more added objects sharing one shape, largest first.</summary>
    /// <param name="added">The objects a package adds.</param>
    /// <param name="threshold">The smallest group size reported.</param>
    public static IReadOnlyList<SameShapeGroup> Find(IEnumerable<AddedObjectShape> added,
        int threshold = Threshold)
    {
        ArgumentNullException.ThrowIfNull(added);
        return [.. added.GroupBy(shape => shape.Key, StringComparer.Ordinal)
            .Where(group => group.Count() >= threshold)
            .Select(group => new SameShapeGroup(group.Key, [.. group.Select(shape => shape.ObjectId)]))
            .OrderByDescending(group => group.Count).ThenBy(group => group.ShapeKey, StringComparer.Ordinal)];
    }
}
