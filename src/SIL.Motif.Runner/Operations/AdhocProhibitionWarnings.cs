using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.DryRun;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Advisory Dry Run finding when an authored or re-directed ad hoc prohibition bans an order that occurs in zero
/// saved Baseline readings while the opposite order occurs in at least one.
/// </summary>
internal static class AdhocProhibitionWarnings
{
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, BaselineParseUse? parse,
        List<ExpectedEffect> effects)
    {
        if (parse?.Words is not { Count: > 0 } words) return;
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var seen = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            CanonicalId? targetId = operation.Kind switch
            {
                AdhocProhibitionCreateOperationKinds.Create => operation.EntityId,
                MoAdhocProhibAdjacencyOperationKinds.SetAdjacency => operation.Target,
                _ => null,
            };
            if (targetId is not { } id || !seen.Add(id.ToGuid())) continue;
            if (!repository.TryGetObject(id.ToGuid(), out var found) || found is not IMoAdhocProhib prohibition) continue;
            if (prohibition.Disabled) continue;
            if (prohibition.Adjacency < 0 || prohibition.Adjacency >= AdhocProhibitionPayload.Adjacencies.Count) continue;

            var adjacency = AdhocProhibitionPayload.Adjacencies[prohibition.Adjacency];
            if (AdhocProhibition.OppositeAdjacency(adjacency) is not { } opposite) continue;

            var (kind, first, rest) = ReadMembers(prohibition);
            if (kind is null || first is null || rest.Length == 0) continue;

            var firstGuid = first.Guid;
            var restGuids = rest.Select(item => item.Guid).ToArray();
            var bannedCount = 0;
            var oppositeCount = 0;
            foreach (var word in words)
            {
                foreach (var reading in word.Readings)
                {
                    var sequence = SequenceFor(reading, kind);
                    if (sequence is null || sequence.Length < 1 + restGuids.Length) continue;
                    if (Matches(sequence, firstGuid, restGuids, adjacency)) bannedCount++;
                    if (Matches(sequence, firstGuid, restGuids, opposite)) oppositeCount++;
                }
            }

            if (bannedCount != 0 || oppositeCount <= 0) continue;
            var bannedOrder = AdhocProhibition.BannedOrder(adjacency, first, rest);
            var oppositeOrder = AdhocProhibition.BannedOrder(opposite, first, rest);
            var warning = $"Prohibition '{bannedOrder}' ({adjacency}) blocks nothing in the saved readings; " +
                $"the opposite order occurs in {oppositeCount} ({oppositeOrder}, {opposite}).";
            effects.Add(new(id, ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new
                {
                    warning,
                    bannedOrder,
                    oppositeOrder,
                    bannedCount,
                    oppositeCount,
                })));
        }
    }

    private static (string? Kind, ICmObject? First, ICmObject[] Others) ReadMembers(IMoAdhocProhib prohibition) =>
        prohibition switch
        {
            IMoMorphAdhocProhib morph => (AdhocProhibitionPayload.Morpheme,
                morph.FirstMorphemeRA, morph.RestOfMorphsRS.Cast<ICmObject>().ToArray()),
            IMoAlloAdhocProhib allo => (AdhocProhibitionPayload.Allomorph,
                allo.FirstAllomorphRA, allo.RestOfAllosRS.Cast<ICmObject>().ToArray()),
            _ => (null, null, Array.Empty<ICmObject>()),
        };

    private static Guid?[]? SequenceFor(BaselineParsedReading reading, string kind)
    {
        if (reading.Morphs is { } morphs)
            return kind == AdhocProhibitionPayload.Morpheme
                ? morphs.Select(item => item.Msa?.ToGuid()).ToArray()
                : morphs.Select(item => item.Form?.ToGuid()).ToArray();
        return kind == AdhocProhibitionPayload.Allomorph
            ? reading.Forms.Select(item => (Guid?)item.ToGuid()).ToArray()
            : null;
    }

    internal static bool Matches(Guid?[] sequence, Guid first, Guid[] rest, string adjacency) => adjacency switch
    {
        "adjacent-to-left" => ContainsContiguous(sequence, [first, .. rest]),
        "adjacent-to-right" => ContainsContiguous(sequence, [.. rest, first]),
        "somewhere-to-left" => FirstBeforeRest(sequence, first, rest),
        "somewhere-to-right" => RestBeforeFirst(sequence, first, rest),
        _ => false,
    };

    private static bool ContainsContiguous(Guid?[] sequence, Guid[] pattern)
    {
        for (var start = 0; start <= sequence.Length - pattern.Length; start++)
        {
            var matched = true;
            for (var offset = 0; offset < pattern.Length; offset++)
            {
                if (sequence[start + offset] != pattern[offset]) { matched = false; break; }
            }
            if (matched) return true;
        }
        return false;
    }

    private static bool MatchesAt(Guid?[] sequence, int start, Guid[] pattern)
    {
        if (start < 0 || start + pattern.Length > sequence.Length) return false;
        for (var offset = 0; offset < pattern.Length; offset++)
            if (sequence[start + offset] != pattern[offset]) return false;
        return true;
    }

    private static bool FirstBeforeRest(Guid?[] sequence, Guid first, Guid[] rest)
    {
        for (var i = 0; i < sequence.Length - rest.Length; i++)
        {
            if (sequence[i] != first) continue;
            for (var j = i + 1; j <= sequence.Length - rest.Length; j++)
                if (MatchesAt(sequence, j, rest)) return true;
        }
        return false;
    }

    private static bool RestBeforeFirst(Guid?[] sequence, Guid first, Guid[] rest)
    {
        for (var j = 0; j <= sequence.Length - rest.Length - 1; j++)
        {
            if (!MatchesAt(sequence, j, rest)) continue;
            for (var i = j + rest.Length; i < sequence.Length; i++)
                if (sequence[i] == first) return true;
        }
        return false;
    }
}
