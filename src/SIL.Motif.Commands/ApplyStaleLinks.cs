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
/// Staleness never lands through a Proposal. Before Apply commits, the patterns of the Guide as the Proposal leaves it are compared with
/// the live project as it was. A pattern is broken by the Proposal when it reads stale, dangling or unreadable now and either did not
/// read so before, or reads so still while the Proposal changed what its stamp covers (its section's claim text, or the analyses it
/// names). Staleness the Proposal does not touch does not block an unrelated Proposal; staleness it touches must be reaffirmed in it,
/// so it cannot pile up with no reason on record. Only stale is reaffirmable; a dangling or unreadable pattern is retired and staged anew.
/// </summary>
internal static class ApplyStaleLinks
{
    /// <summary>What the Proposal could change about one pattern: its state and the two hashes its stamp is compared with.</summary>
    internal sealed record Observation(string State, string? Claim, string? Morphemes);

    /// <summary>Each pattern's observation in <paramref name="cache"/>, by the pattern item's guid.</summary>
    internal static IReadOnlyDictionary<Guid, Observation> Snapshot(LcmCache cache) =>
        Observe(cache, GdrPatternReader.Scan(cache)).ToDictionary(pair => pair.Pattern.Id, pair => pair.Observation);

    private static List<(GdrPattern Pattern, Observation Observation)> Observe(LcmCache cache, IEnumerable<GdrPattern> patterns)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var claims = new Dictionary<Guid, string?>();
        var seen = new HashSet<Guid>();
        var result = new List<(GdrPattern, Observation)>();
        foreach (var pattern in patterns)
        {
            if (!seen.Add(pattern.Id)) continue;
            string? claim = null, morphemes = null;
            if (pattern.Block is not null && repository.TryGetObject(pattern.Section, out var owner) && owner is ICmPossibility section)
            {
                if (!claims.TryGetValue(pattern.Section, out claim)) claims[pattern.Section] = claim = GuideClaimStamp.Of(section);
                morphemes = GuideMorphemeStamp.Of(pattern.Forms.SelectMany(form => form.Morphemes).Distinct()
                    .Select(guid => repository.TryGetObject(guid, out var found) ? found : null).OfType<IMoMorphSynAnalysis>().ToList(), pattern.Block.GlossWs);
            }
            result.Add((pattern, new Observation(pattern.State, claim, morphemes)));
        }
        return result;
    }

    /// <summary>The patterns that read stale, dangling or unreadable in <paramref name="after"/> that the Proposal broke or touched.</summary>
    internal static IReadOnlyList<GdrPattern> Broken(IReadOnlyDictionary<Guid, Observation> before, LcmCache after) =>
        [.. Observe(after, GdrPatternReader.Scan(after)).Where(pair => pair.Pattern.State is GdrPattern.Stale or GdrPattern.DanglingState or GdrPattern.Unreadable &&
            (!before.TryGetValue(pair.Pattern.Id, out var was) || was.State != pair.Observation.State || was.Claim != pair.Observation.Claim ||
             was.Morphemes != pair.Observation.Morphemes)).Select(pair => pair.Pattern)];

    /// <summary>The check Apply runs after the operations and before the commit; throws <see cref="StaleLinksRefusal"/> when a pattern is broken.</summary>
    internal static void Verify(string proposalId, IReadOnlyDictionary<Guid, Observation> before, LcmCache after)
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
        var unrepairable = broken.Where(pattern => pattern.State != GdrPattern.Stale).Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).ToList();
        if (stale.Count > 0)
            text.Append("If they still hold, reaffirm them in a Draft with one command, then finalize, dry-run and apply again: " +
                "motif guide reaffirm --project <fwdata> --reason \"<one line: why they still hold>\". It covers the patterns a Draft touches " +
                $"(a finalized Proposal cannot be reopened directly by a person: decline it with motif reject --proposal {proposalId} " +
                $"--project <fwdata> and stage the reaffirm in a new Draft, or add --draft review/{proposalId} if an agent reopened it); " +
                "staleness this Proposal does not touch is cleared separately with --section <section-id>. ");
        if (unrepairable.Count > 0)
            text.Append("A dangling or unreadable pattern cannot be reaffirmed: retire it in a Draft with motif guide pattern retire <pattern-id> --project <fwdata> " +
                $"(ids: {string.Join(", ", unrepairable.Take(5))}) and stage a new one if it should still cover words.");
        var first = stale.Count > 0 ? stale[0].Section : broken[0].Section;
        var count = broken.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var facts = new Dictionary<string, string> { ["proposalId"] = proposalId, ["section"] = CanonicalId.FromGuid(first).Value, ["patterns"] = count };
        if (stale.Count > 0) throw new StaleLinksRefusal(text.ToString(), facts);
        facts["pattern"] = unrepairable[0];
        throw new DanglingLinksRefusal(text.ToString(), facts);
    }

    /// <summary>The refusal <c>apply.stale-links</c>: at least one broken pattern is stale and reaffirmable.</summary>
    internal sealed class StaleLinksRefusal(string message, IReadOnlyDictionary<string, string> facts)
        : ProposalRefusalException(RefusalCodes.ApplyStaleLinks, FailureReason.Refused, message, facts);

    /// <summary>The refusal <c>apply.dangling-links</c>: every broken pattern is dangling or unreadable, so only a retire clears it.</summary>
    internal sealed class DanglingLinksRefusal(string message, IReadOnlyDictionary<string, string> facts)
        : ProposalRefusalException(RefusalCodes.ApplyDanglingLinks, FailureReason.Refused, message, facts);
}
