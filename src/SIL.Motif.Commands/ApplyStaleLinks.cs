using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Staleness never lands through a Proposal. Before Apply commits, the patterns
/// of the Guide as the Proposal leaves it are compared with the live project as it was: a pattern that reads stale, dangling or unreadable
/// now and did not read so before is a pattern this Proposal broke, and Apply is refused with nothing written. Staleness already in the
/// project does not block an unrelated Proposal. Only stale is reaffirmable; a dangling or unreadable pattern is retired and staged anew.
/// </summary>
internal static class ApplyStaleLinks
{
    /// <summary>Each pattern's state in <paramref name="cache"/>, by the pattern item's guid.</summary>
    internal static IReadOnlyDictionary<Guid, string> Snapshot(LcmCache cache) =>
        GdrPatternReader.Scan(cache).GroupBy(pattern => pattern.Id).ToDictionary(group => group.Key, group => group.First().State);

    /// <summary>The patterns that read stale, dangling or unreadable in <paramref name="after"/> and did not read so in <paramref name="before"/>.</summary>
    internal static IReadOnlyList<GdrPattern> Broken(IReadOnlyDictionary<Guid, string> before, LcmCache after) =>
        [.. GdrPatternReader.Scan(after).Where(pattern => pattern.State is GdrPattern.Stale or GdrPattern.DanglingState or GdrPattern.Unreadable &&
            !(before.TryGetValue(pattern.Id, out var was) && was == pattern.State))];

    /// <summary>The check Apply runs after the operations and before the commit; throws <see cref="StaleLinksRefusal"/> when a pattern is broken.</summary>
    internal static void Verify(string proposalId, IReadOnlyDictionary<Guid, string> before, LcmCache after)
    {
        var broken = Broken(before, after);
        if (broken.Count == 0) return;
        var repository = after.ServiceLocator.ObjectRepository;
        string Number(Guid section) => repository.TryGetObject(section, out var item) && item is ICmPossibility possibility
            ? GdrSectionSupport.NumberOf(after, possibility) is { Length: > 0 } number ? number : CanonicalId.FromGuid(section).Value
            : CanonicalId.FromGuid(section).Value;
        var bySection = broken.GroupBy(pattern => pattern.Section).Select(group => (Section: group.Key, Patterns: group.ToList())).ToList();
        var text = new StringBuilder();
        text.Append($"Proposal {proposalId} would leave {broken.Count} ambiguity pattern(s) stale, dangling or unreadable that the project does not hold so now; nothing was applied. ");
        text.Append(string.Join("; ", bySection.Take(5).Select(group =>
            $"{Number(group.Section)}: {group.Patterns.Count} ({string.Join(", ", group.Patterns.Select(pattern => pattern.State).Distinct())})")));
        if (bySection.Count > 5) text.Append($"; and {bySection.Count - 5} more section(s)");
        text.Append(". ");
        var stale = broken.Where(pattern => pattern.State == GdrPattern.Stale).ToList();
        var first = stale.Count > 0 ? stale[0].Section : broken[0].Section;
        if (stale.Count > 0)
            text.Append("If they still hold, reopen the Proposal's Draft and reaffirm them in it with one scoped command, then finalize, dry-run and apply again: " +
                $"motif guide reaffirm --project <fwdata> --reason \"<one line: why they still hold>\" [--section {Number(first)}]. ");
        var unrepairable = broken.Where(pattern => pattern.State != GdrPattern.Stale).Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).Take(5).ToList();
        if (unrepairable.Count > 0)
            text.Append("A dangling or unreadable pattern cannot be reaffirmed: retire it in the Proposal with motif guide pattern retire <pattern-id> " +
                $"(ids: {string.Join(", ", unrepairable)}) and stage a new one if it should still cover words.");
        throw new StaleLinksRefusal(text.ToString(), proposalId, CanonicalId.FromGuid(first).Value, broken.Count);
    }

    /// <summary>The refusal <c>apply.stale-links</c>.</summary>
    internal sealed class StaleLinksRefusal(string message, string proposalId, string section, int count)
        : ProposalRefusalException(RefusalCodes.ApplyStaleLinks, FailureReason.Refused, message,
            new Dictionary<string, string> { ["proposalId"] = proposalId, ["section"] = section, ["patterns"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture) });
}
