using System.Globalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Names, in the existing why-not rejection, the stop PanGloss recorded for the word in its rejection trace. A
/// candidate the parser's why-not could only call <c>no_morph_match</c> becomes <c>environment_unmet</c> when the trace
/// records an unmet environment on an allomorph of an expected morph; the other stops (budget, path_cap,
/// validity_rejected, cut, cut_unattributed) are added to the same sentence. Nothing here infers a cause the trace did not
/// record, and a trace that cannot be had leaves the parser's answer unchanged.
/// </summary>
internal static class WhyNotTraceStops
{
    /// <summary>Stop reasons that name no expected morph.</summary>
    private static readonly string[] WordStops =
        ["budget", "path_cap", "validity_rejected", RejectionTraceSentences.CutUnattributed];

    private const int MaxUnmatchedAllomorphs = 2;

    internal static bool Wants(WhyNotCandidateResult candidate) =>
        candidate is { Result: "rejected", Rejection.Kind: "no_morph_match" } or { Result: "unknown" };

    internal static WhyNotResponse Apply(WhyNotResponse response, RejectionTraceResponse trace)
    {
        var events = trace.Paths.Select(p => p.EarliestRejection).OfType<RejectionTraceEvent>().ToList();
        if (events.Count == 0) return response;
        var shortened = 0;
        var candidates = response.Candidates
            .Select(c => Wants(c) ? Apply(c, events, response.Candidates, ref shortened) : c).ToList();
        return response with
        {
            Candidates = candidates,
            Bound = shortened == 0 ? response.Bound
                : response.Bound with { SentencesShortened = response.Bound.SentencesShortened + shortened },
        };
    }

    private static WhyNotCandidateResult Apply(
        WhyNotCandidateResult candidate, List<RejectionTraceEvent> events, IReadOnlyList<WhyNotCandidateResult> all,
        ref int shortened)
    {
        var matched = candidate.Rejection is null ? null
            : Tied(candidate, events, all, e => e is { Reason: "environment_unmet", Unmet: { Count: > 0 } })
              ?? Tied(candidate, events, all, e => e.Reason == "lookup_features");
        var rest = RestOf(events, matched, candidate);
        if (matched is not null && candidate.Rejection is { } rejection)
        {
            if (matched.Reason == "environment_unmet")
            {
                var body = RejectionTraceProjection.UnmetBody(matched.Subject, matched.Unmet!, matched.UnmetOmitted);
                return candidate with
                {
                    Rejection = rejection with
                    {
                        Kind = "environment_unmet",
                        Plain = Shorten($"Expected {candidate.Candidate}: on a path for this word, {body}.{rest}", ref shortened),
                        Provenance = "trace_recorded",
                        Target = Target(matched.Subject),
                        Environment = Environment(matched),
                    },
                };
            }
            var targetObject = EventTarget(matched);
            var features = matched.FeatureClashes ?? [];
            var subjectLead = features.Count > 0
                ? $"{RejectionTraceProjection.LookupFeaturesSubject(matched.Subject, matched.Related)}: " +
                  $"feature clash on {RejectionTraceProjection.FeatureClashesBody(features, matched.FeatureClashesOmitted)}"
                : matched.Sentence.TrimEnd('.');
            if (subjectLead.Length > 0)
                subjectLead = char.ToLowerInvariant(subjectLead[0]) + subjectLead[1..];
            return candidate with
            {
                Rejection = rejection with
                {
                    Kind = "feature_clash",
                    Plain = Shorten($"Expected {candidate.Candidate}: on a path for this word, {subjectLead}.{rest}", ref shortened),
                    Provenance = "trace_recorded",
                    Target = Target(targetObject),
                    Features = features,
                    FeaturesOmitted = matched.FeatureClashesOmitted,
                },
            };
        }
        if (rest.Length == 0) return candidate;
        return candidate.Rejection is { } plain
            ? candidate with { Rejection = plain with { Plain = Shorten(plain.Plain + rest, ref shortened) } }
            : candidate with { StopNote = Shorten((candidate.StopNote ?? string.Empty) + rest, ref shortened) };
    }

    private static string Shorten(string text, ref int shortened)
    {
        if (text.Length <= WhyNotLimits.MaxSentence) return text;
        shortened++;
        var length = WhyNotLimits.MaxSentence - 1;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }

    /// <summary>The word's other recorded stops, as one sentence.</summary>
    private static string RestOf(List<RejectionTraceEvent> events, RejectionTraceEvent? matched, WhyNotCandidateResult candidate)
    {
        var parts = new List<string>();
        var others = events.Where(e => e is { Reason: "environment_unmet", Unmet: { Count: > 0 } } && !ReferenceEquals(e, matched))
            .GroupBy(e => RejectionTraceProjection.Label(e.Subject)).ToList();
        foreach (var group in others.Take(MaxUnmatchedAllomorphs))
        {
            var first = group.First();
            parts.Add(RejectionTraceProjection.UnmetBody(first.Subject, first.Unmet!, first.UnmetOmitted)
                + (matched is null ? " (not tied to " + candidate.Candidate + ")" : string.Empty));
        }
        if (others.Count > MaxUnmatchedAllomorphs)
            parts.Add((others.Count - MaxUnmatchedAllomorphs).ToString(CultureInfo.InvariantCulture) + " more allomorph(s) with an unmet environment");
        var matchedTargetLabel = matched is { Reason: "lookup_features" }
            ? RejectionTraceProjection.Label(EventTarget(matched))
            : null;
        var featureStops = events.Where(e => e.Reason == "lookup_features" && !ReferenceEquals(e, matched) &&
                !(matchedTargetLabel is not null &&
                  string.Equals(RejectionTraceProjection.Label(EventTarget(e)), matchedTargetLabel, StringComparison.Ordinal) &&
                  string.Equals(e.Sentence, matched!.Sentence, StringComparison.Ordinal)))
            .GroupBy(e => RejectionTraceProjection.Label(EventTarget(e))).ToList();
        foreach (var group in featureStops.Take(MaxUnmatchedAllomorphs))
        {
            var first = group.First();
            var sentence = first.Sentence.TrimEnd('.');
            parts.Add(matched is null ? sentence + " (not tied to " + candidate.Candidate + ")" : sentence);
        }
        if (featureStops.Count > MaxUnmatchedAllomorphs)
            parts.Add((featureStops.Count - MaxUnmatchedAllomorphs).ToString(CultureInfo.InvariantCulture) + " more root(s) rejected for features");
        foreach (var reason in WordStops)
        {
            var count = events.Count(e => e.Reason == reason);
            if (count == 0) continue;
            parts.Add(reason == RejectionTraceSentences.CutUnattributed
                ? $"{reason} on {count.ToString(CultureInfo.InvariantCulture)} path(s) (BUG INDICATOR: report it to PanGloss)"
                : $"{reason} on {count.ToString(CultureInfo.InvariantCulture)} path(s)");
        }
        return parts.Count == 0 ? string.Empty : " The word's trace also recorded: " + string.Join("; ", parts) + ".";
    }

    /// <summary>The one matching event tied most specifically to this candidate alone.</summary>
    private static RejectionTraceEvent? Tied(
        WhyNotCandidateResult candidate, List<RejectionTraceEvent> events, IReadOnlyList<WhyNotCandidateResult> all,
        Func<RejectionTraceEvent, bool> predicate)
    {
        var matching = events.Where(predicate).ToList();
        var levels = matching.Select(e => (Event: e, Level: Level(e, candidate))).Where(x => x.Level > 0).ToList();
        if (levels.Count == 0) return null;
        var best = levels.Max(x => x.Level);
        var top = levels.Where(x => x.Level == best).Select(x => x.Event).ToList();
        if (top.Select(e => RejectionTraceProjection.Label(EventTarget(e))).Distinct(StringComparer.Ordinal).Count() != 1) return null;
        var chosen = top[0];
        var contested = all.Any(other => !ReferenceEquals(other, candidate) && other.Rejection is not null &&
            Level(chosen, other) >= best);
        return contested ? null : chosen;
    }

    private static RejectionTraceObject EventTarget(RejectionTraceEvent ev) =>
        ev.Reason == "lookup_features"
            ? ev.Related.FirstOrDefault(r => r.Role == "candidate")?.Object ?? ev.Subject
            : ev.Subject;

    /// <summary>0 for no shared id across subject and candidate, else 3 form, 2 MSA, 1 entry or target.</summary>
    private static int Level(RejectionTraceEvent ev, WhyNotCandidateResult candidate)
    {
        var traceEntries = EntryIdsOf(ev);
        var level = Level(ev.Subject, candidate, traceEntries);
        foreach (var related in ev.Related.Where(r => r.Role == "candidate"))
            level = Math.Max(level, Level(related.Object, candidate, traceEntries));
        return level;
    }

    private static HashSet<string> EntryIdsOf(RejectionTraceEvent ev)
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        void Collect(RejectionTraceObject obj)
        {
            foreach (var id in obj.Ids)
                if (id.Kind == "entry" || id.Relation == "owning_entry")
                    entries.Add(id.Id);
        }
        Collect(ev.Subject);
        foreach (var related in ev.Related.Where(r => r.Role == "candidate"))
            Collect(related.Object);
        return entries;
    }

    /// <summary>0 for no shared id or entry mismatch, else 3 form, 2 MSA, 1 entry or target.</summary>
    private static int Level(RejectionTraceObject allomorph, WhyNotCandidateResult candidate, HashSet<string> traceEntries)
    {
        if (candidate.Rejection is not { } rejection) return 0;
        var level = 0;
        foreach (var id in allomorph.Ids)
        {
            foreach (var morph in rejection.Morphs)
            {
                if (traceEntries.Count > 0 && morph.EntryGuid is { } morphEntry &&
                    CanonicalOf(morphEntry) is { } canonicalEntry && !traceEntries.Contains(canonicalEntry))
                    continue;
                if (Same(id.Id, morph.FormGuid)) level = Math.Max(level, 3);
                else if (Same(id.Id, morph.MsaGuid)) level = Math.Max(level, 2);
                else if (Same(id.Id, morph.EntryGuid)) level = Math.Max(level, 1);
            }
            if (Same(id.Id, rejection.Target?.FieldWorksGuid)) level = Math.Max(level, 1);
        }
        return level;
    }

    private static string? CanonicalOf(string guid) =>
        Guid.TryParse(guid, out var parsed) ? CanonicalId.FromGuid(parsed).ToString() : null;

    private static bool Same(string canonical, string? guid) =>
        guid is not null && Guid.TryParse(guid, out var parsed) && CanonicalId.FromGuid(parsed).ToString() == canonical;

    private static WhyNotTarget Target(RejectionTraceObject obj)
    {
        var subjectId = obj.Ids.FirstOrDefault(i => i.IsSubject);
        var guid = subjectId is null ? null : ToGuid(subjectId.Id);
        return new WhyNotTarget(obj.Kind, RejectionTraceProjection.Label(obj), guid,
            guid ?? WhyNotTarget.NoFieldWorksTarget);
    }

    private static WhyNotEnvironment Environment(RejectionTraceEvent matched)
    {
        var choices = matched.Unmet!.Select((u, index) =>
            new WhyNotEnvironmentChoice(index, EnvironmentGuid(u.Environment), null, u.Side)).ToList();
        var allomorph = RejectionTraceProjection.Label(matched.Subject);
        if (choices.Count == 1)
        {
            var only = choices[0];
            return new WhyNotEnvironment(allomorph, null, null, null, only.FieldWorksGuid,
                only.FieldWorksGuid ?? WhyNotTarget.NoFieldWorksTarget, null, null, only.Side);
        }
        return new WhyNotEnvironment(allomorph, null, null, null, null,
            "see environments: " + choices.Count.ToString(CultureInfo.InvariantCulture) + " targets", null, choices);
    }

    private static string? EnvironmentGuid(RejectionTraceObject environment) =>
        environment.Ids.FirstOrDefault(i => i.IsSubject) is { } id ? ToGuid(id.Id) : null;

    private static string? ToGuid(string canonical) =>
        CanonicalId.TryParse(canonical, out var id) ? id.ToGuid().ToString() : null;
}
