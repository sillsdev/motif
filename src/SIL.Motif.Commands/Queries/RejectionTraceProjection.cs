using System;
using System.Globalization;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Maps one <c>pangloss.diagnostic</c> capture to Motif's response: PanGloss's authored GUIDs become canonical ids,
/// and anything it could not bind to authored data stays an explicit unknown. Nothing here runs a parser or infers a
/// cause the capture did not record.
/// </summary>
public static class RejectionTraceProjection
{
    /// <summary>Projects the single row of a capture, keeping at most <paramref name="maxPaths"/> terminal paths.</summary>
    public static RejectionTraceResponse Project(
        RejectionTraceDocument document, string input, string tracedAgainst, int maxPaths, string? depthWayOut = null)
    {
        var header = document.Header;
        var grammar = Obj(header, "grammar");
        var mappings = new Dictionary<(string Kind, string Key), JsonElement>();
        foreach (var mapping in document.Of("mapping"))
        {
            var o = mapping.GetProperty("object");
            mappings[(Str(o, "kind")!, Str(o, "key")!)] = o;
        }
        var events = document.Of("event").ToDictionary(e => e.GetProperty("eventId").GetInt32());
        var wordEnd = document.Of("word_end").FirstOrDefault();

        var outputs = document.Of("output").Select(o => ToOutput(o, mappings)).ToList();
        var outputsShown = outputs.Take(RejectionTraceLimits.OutputPreviewCap).ToList();

        var terminal = document.Of("path").Where(p => Str(p, "outcome") != "intermediate").ToList();
        var shown = terminal.Take(maxPaths).Select(p => ToPath(p, events, mappings)).ToList();

        var search = wordEnd.ValueKind == JsonValueKind.Object ? Obj(wordEnd, "search") : default;
        var capture = wordEnd.ValueKind == JsonValueKind.Object ? Obj(wordEnd, "capture") : default;
        var notes = new List<string>
        {
            "Each stop is the first terminal decision PanGloss recorded on that path; optional skips and failed " +
            "alternatives on a surviving path are observations, not causes.",
        };
        if (search.ValueKind == JsonValueKind.Object && Str(search, "status") != "complete")
            notes.Add("The search did not run to completion, so a path with no recorded stop is not a proven dead end.");
        if (StopReasonsOf(search).Contains(RejectionTraceSearch.WorkLimitStopReason))
            notes.Add("PanGloss stopped this word at its work limit, so the paths shown are partial; a higher limit may find more.");
        if (StopReasonsOf(search).Contains(RejectionTraceSearch.DepthStopReason))
            notes.Add("PanGloss stopped this word at its compound depth, so the paths shown are partial. " + (depthWayOut ?? ParseEnding.DepthWayOut));
        if (terminal.Count == 0)
            notes.Add("PanGloss kept no terminal path for this word.");
        if (shown.Any(p => p.EarliestRejection?.Reason == RejectionTraceSentences.CutUnattributed))
            notes.Add("BUG INDICATOR: a path ends in cut_unattributed, which PanGloss records only when a ceiling stopped " +
                "the row and no site named the path it cut. Report it to PanGloss with the word and the caps; it is not a grammar finding.");
        var compoundSeen = events.Values.Any(e => Str(e, "reason") is { } r &&
            (r == RejectionTraceSentences.CompoundNonheadNotRoot || CompoundMember(r) is not null));
        var cutBy = Strings(capture, "truncatedBy");
        var droppedEvents = Count(capture, "omittedEvents");
        if (compoundSeen && (cutBy.Count > 0 || droppedEvents.Value is > 0 || droppedEvents.Accuracy != "exact"))
            notes.Add("PanGloss's capture dropped events" + (cutBy.Count > 0 ? " (cut off by " + string.Join(", ", cutBy) + ")" : string.Empty) +
                " and keeps at most four compound-rule observations per row, so the compound-rule reason that explains this word may be missing. " +
                "Run 'motif explain --word <word> --max-paths 64' for the widest capture, or 'motif explain --word <word> --show steps --project <fwdata>' for the full tree trace.");
        if (outputs.Count > 0 && terminal.Any(p => Str(p, "outcome") == "rejected"))
            notes.Add("The word has outputs; the rejected paths are other candidates for the same spelling.");

        return new RejectionTraceResponse(
            "parse", input, tracedAgainst,
            new RejectionTraceProducer(Str(header, "parserVersion") ?? "unknown", Str(header, "parserBuild") ?? "unknown",
                RejectionTraceDocument.Format, Str(header, "mode") ?? "unknown",
                Str(grammar, "hash"), Str(grammar, "semantics")),
            new RejectionTraceSearch(Str(search, "status") ?? "unknown", Str(search, "outputCensus") ?? "unavailable",
                Num(search, "outputCount"), Num(search, "workUnits"), Strings(search, "stopReasons"))
            {
                ErrorCode = search.ValueKind == JsonValueKind.Object ? Str(Obj(search, "error"), "code") : null,
                WorkCap = WorkCapOf(Obj(Obj(header, "searchOptions"), "workCap")),
            },
            new RejectionTraceCapture(Str(capture, "coverage") ?? "none", Strings(capture, "truncatedBy"),
                Count(capture, "omittedPaths"), Count(capture, "omittedEvents"), Count(capture, "omittedOutputs")),
            outputsShown, shown,
            new RejectionTraceBound(maxPaths, terminal.Count, shown.Count, terminal.Count - shown.Count,
                outputsShown.Count, outputs.Count - outputsShown.Count))
        { Notes = notes };
    }

    private static List<string> StopReasonsOf(JsonElement search) => Strings(search, "stopReasons");

    private static RejectionTraceWorkCap? WorkCapOf(JsonElement resource) =>
        resource.ValueKind == JsonValueKind.Object && Str(resource, "state") is { } state
            ? new RejectionTraceWorkCap(state, state == "bounded" ? Num(resource, "value") : null)
            : null;

    private static RejectionTracePath ToPath(
        JsonElement path, Dictionary<int, JsonElement> events, Dictionary<(string, string), JsonElement> mappings)
    {
        var outcome = Str(path, "outcome")!;
        var id = path.GetProperty("pathId").GetInt32();
        int? parent = Str(path, "parentStatus") == "retained" ? Int(path, "parentPathId") : null;
        var outputId = Int(path, "outputId");
        var firstReject = Int(path, "firstRejectEventId");
        var route = RouteOf(Obj(path, "route"), mappings);
        if (outcome == "accepted")
            return new RejectionTracePath(id, parent, Int(path, "depth"), outcome, "accepted", outputId, null, null,
                outputId is null ? "This path produced an output that was not kept." : $"This path produced output {outputId}.")
            { Route = route };
        if (firstReject is { } eventId && events.TryGetValue(eventId, out var recorded))
        {
            var rejection = ToEvent(recorded, mappings);
            var attribution = outcome is "observed" or "merged" or "cut" ? outcome : "rejected";
            return new RejectionTracePath(id, parent, Int(path, "depth"), outcome, attribution, null, rejection, null,
                rejection.Sentence)
            { Route = route };
        }
        var why = outcome == "rejected"
            ? "unknown: PanGloss marked the path rejected but kept no terminal event for it"
            : $"unknown: PanGloss recorded this {outcome} path with no event naming why, which {RejectionTraceDocument.Format} does not allow; report it to PanGloss";
        return new RejectionTracePath(id, parent, Int(path, "depth"), outcome, "unknown", null, null, why,
            "Motif cannot name where this path stopped; " + why["unknown: ".Length..] + ".")
        { Route = route };
    }

    private static RejectionTraceRoute? RouteOf(JsonElement route, Dictionary<(string, string), JsonElement> mappings) =>
        route.ValueKind != JsonValueKind.Object ? null
            : new RejectionTraceRoute(Strings(route, "names"),
                route.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
                    ? values.EnumerateArray().Select(v => ToObject(Str(v, "kind")!, Str(v, "key")!, mappings)).ToList() : []);

    private static RejectionTraceEvent ToEvent(JsonElement e, Dictionary<(string, string), JsonElement> mappings)
    {
        var reason = Str(e, "reason")!;
        var refs = e.GetProperty("objectRefs").EnumerateArray().ToList();
        var subjectRef = refs.FirstOrDefault(r => Str(r, "role") == "subject");
        var subject = subjectRef.ValueKind == JsonValueKind.Object
            ? ToObject(Str(subjectRef, "kind")!, Str(subjectRef, "key")!, mappings)
            : Unmapped("unknown", string.Empty, "the event names no subject");
        var related = refs.Where(r => Str(r, "role") != "subject")
            .Select(r => new RejectionTraceRelated(Str(r, "role")!, ToObject(Str(r, "kind")!, Str(r, "key")!, mappings)))
            .ToList();
        var kind = Str(e, "kind") ?? "reject";
        var operands = Obj(e, "operands");
        var omitted = 0;
        var unmet = reason == "environment_unmet" ? UnmetOf(operands, mappings, out omitted) : new List<RejectionTraceUnmetEnvironment>();
        var clashesOmitted = 0;
        var clashes = reason == "lookup_features"
            ? FeatureClashesOf(operands, mappings, out clashesOmitted)
            : new List<WhyNotFeature>();
        var sentence = unmet.Count > 0
            ? UnmetSentence(subject, unmet, omitted)
            : reason == "lookup_features"
                ? LookupFeaturesSentence(subject, related, operands, mappings, clashes, clashesOmitted)
                : reason == RejectionTraceSentences.CompoundNonheadNotRoot
                    ? CompoundNonheadSentence(subject, related, operands)
                    : CompoundMemberSentence(reason, kind, subject, related, operands, mappings)
                        ?? RejectionTraceSentences.For(reason, kind);
        return new RejectionTraceEvent(e.GetProperty("eventId").GetInt32(), Str(e, "direction")!, Str(e, "stage")!, reason,
            subject, related, Operands(reason, operands, mappings), sentence)
        {
            Unmet = unmet.Count > 0 ? unmet : null,
            UnmetOmitted = omitted,
            FeatureClashes = clashes.Count > 0 ? clashes : null,
            FeatureClashesOmitted = clashesOmitted,
        };
    }

    /// <summary>Labels the subject of a <c>lookup_features</c> stop, including its candidate object when distinct.</summary>
    internal static string LookupFeaturesSubject(
        RejectionTraceObject subject, IReadOnlyList<RejectionTraceRelated> related)
    {
        var kind = subject.Kind.Length > 0
            ? char.ToUpperInvariant(subject.Kind[0]) + subject.Kind[1..]
            : "Object";
        var candidate = related.FirstOrDefault(r => r.Role == "candidate")?.Object;
        if (candidate is null ||
            (string.Equals(candidate.Kind, subject.Kind, StringComparison.Ordinal) &&
             string.Equals(candidate.Key, subject.Key, StringComparison.Ordinal)))
            return $"{kind} {Label(subject)}";
        return $"{kind} {Label(subject)} ({candidate.Kind} {Label(candidate)})";
    }

    /// <summary>Formats feature clashes as <c>path (required R, had A)</c>, separated by semicolons.</summary>
    internal static string FeatureClashesBody(IReadOnlyList<WhyNotFeature> clashes, int omitted) =>
        string.Join("; ", clashes.Select(f => $"{f.Path} (required {f.Required}, had {f.Actual})")) +
        (omitted > 0 ? $"; and {omitted.ToString(CultureInfo.InvariantCulture)} more" : string.Empty);

    /// <summary>Names the root and the clashing or reported features on a <c>lookup_features</c> stop.</summary>
    private static string LookupFeaturesSentence(
        RejectionTraceObject subject, IReadOnlyList<RejectionTraceRelated> related, JsonElement operands,
        Dictionary<(string, string), JsonElement> mappings, IReadOnlyList<WhyNotFeature> clashes, int clashesOmitted)
    {
        var baseText = $"{LookupFeaturesSubject(subject, related)}: {RejectionTraceSentences.For("lookup_features", "reject")}";
        if (clashes.Count > 0)
            return baseText[..^1] + $" (clash: {FeatureClashesBody(clashes, clashesOmitted)}).";
        var clause = FeatureClause(operands, mappings, "requires", "has");
        if (clause.Length > 0) return baseText[..^1] + clause + ".";
        var features = FeatureList(operands, "features", mappings, RejectionTraceLimits.SentenceFeatureCap);
        return features is null ? baseText : baseText[..^1] + $" (features {features}).";
    }

    /// <summary>Names the compounding rule, its subrule and the dropped first-member shapes.</summary>
    private static string CompoundNonheadSentence(
        RejectionTraceObject rule, IReadOnlyList<RejectionTraceRelated> related, JsonElement operands)
    {
        var subrule = related.FirstOrDefault(r => r.Role == "constraint_owner");
        var shapes = Strings(operands, "examples");
        if (shapes.Count == 0 && Str(Obj(operands, "built"), "value") is { } built) shapes.Add(built);
        var occurrences = Num(operands, "occurrences");
        var text = $"Compounding rule {Label(rule)}" +
            (subrule is null ? string.Empty : $" (subrule {Label(subrule.Object)})") +
            " dropped " + (occurrences is { } n
                ? n.ToString(CultureInfo.InvariantCulture) + (n == 1 ? " split" : " splits")
                : "splits") +
            " of this word whose first member is not a root allomorph" +
            (shapes.Count > 0 ? ", for example " + string.Join(", ", shapes.Select(x => $"'{x}'")) : string.Empty) + ".";
        return text + " This is an observation, not a stop.";
    }

    private static (string Member, string What)? CompoundMember(string reason) => reason switch
    {
        "head_pattern" => ("head", "pattern"),
        "nonhead_pattern" => ("non-head", "pattern"),
        "head_required_syntactic_features" => ("head", "syntactic"),
        "nonhead_required_syntactic_features" => ("non-head", "syntactic"),
        "head_productivity_features" => ("head", "productivity"),
        "nonhead_productivity_features" => ("non-head", "productivity"),
        _ => null,
    };

    /// <summary>The sentence for the six compound member reasons, or null for any other reason.</summary>
    private static string? CompoundMemberSentence(
        string reason, string kind, RejectionTraceObject rule, IReadOnlyList<RejectionTraceRelated> related,
        JsonElement operands, Dictionary<(string, string), JsonElement> mappings)
    {
        if (CompoundMember(reason) is not var (member, what)) return null;
        var subrule = related.FirstOrDefault(r => r.Role == "constraint_owner");
        var site = $"Compounding rule {Label(rule)}" +
            (subrule is null ? string.Empty : $" (subrule {Label(subrule.Object)})");
        string text;
        switch (what)
        {
            case "pattern":
                var shape = Str(Obj(operands, "built"), "value");
                var spelled = shape is null ? $"the {member} member" : $"the {member} member '{shape}'";
                var ruleSite = $"Compounding rule {Label(rule)}";
                text = kind == "reject"
                    ? $"{ruleSite}: no subrule's {member} pattern matches {spelled}" +
                        (subrule is null ? "." : $"; the last failure was subrule {Label(subrule.Object)}.")
                    : $"{site}: {spelled} does not match the subrule's {member} pattern.";
                break;
            case "syntactic":
                text = $"{site}: the {member} member's features do not unify with the syntactic features the rule requires" +
                    FeatureClause(operands, mappings, "requires", "the member has") + ".";
                break;
            default:
                var nonhead = reason.StartsWith("nonhead", StringComparison.Ordinal);
                var who = nonhead ? "a root matching the subrule's first member" : "the head member";
                text = $"{site}: {who} lacks the MPR features the rule's {member} productivity restriction requires" +
                    FeatureClause(operands, mappings, "requires", nonhead ? "the first such root has" : "the head has") + ".";
                break;
        }
        return kind == "observe" ? text + " This is an observation, not a stop." : text;
    }

    /// <summary>The clause <c>(requires [a]; has [b])</c>, or nothing without a required list.</summary>
    private static string FeatureClause(
        JsonElement operands, Dictionary<(string, string), JsonElement> mappings, string requiredWord, string actualWord)
    {
        var required = FeatureList(operands, "required", mappings, RejectionTraceLimits.SentenceFeatureCap);
        if (required is null) return string.Empty;
        var actual = FeatureList(operands, "actual", mappings, RejectionTraceLimits.SentenceFeatureCap);
        return $" ({requiredWord} {required}" + (actual is null ? string.Empty : $"; {actualWord} {actual}") + ")";
    }

    /// <summary>A feature array as <c>[a, b]</c>, capped; unnamed entries are counted.</summary>
    private static string? FeatureList(
        JsonElement operands, string name, Dictionary<(string, string), JsonElement> mappings, int cap = int.MaxValue)
    {
        if (operands.ValueKind != JsonValueKind.Object || !operands.TryGetProperty(name, out var list) ||
            list.ValueKind != JsonValueKind.Array) return null;
        var items = new List<string>();
        var skipped = 0;
        foreach (var item in list.EnumerateArray())
        {
            // A required entry wraps the feature with its polarity and order; an actual entry is the feature itself.
            var feature = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("feature", out var inner) ? inner : item;
            var path = ObjectLabels(feature, "path", mappings);
            if (path.Count == 0) { skipped++; continue; }
            var values = ObjectLabels(feature, "values", mappings);
            items.Add(string.Join("/", path) + (values.Count > 0 ? "=" + string.Join("|", values) : string.Empty));
        }
        if (items.Count == 0 && skipped == 0) return name == "required" ? null : "[]";
        var shown = items.Take(cap).ToList();
        var text = string.Join(", ", shown) + (items.Count > shown.Count
            ? $"{(shown.Count > 0 ? ", " : string.Empty)}and {(items.Count - shown.Count).ToString(CultureInfo.InvariantCulture)} more" : string.Empty);
        if (skipped > 0)
            text += (text.Length > 0 ? "; " : string.Empty) +
                $"{skipped.ToString(CultureInfo.InvariantCulture)} the trace gives no name for";
        return "[" + text + "]";
    }

    private static List<WhyNotFeature> FeatureClashesOf(
        JsonElement operands, Dictionary<(string, string), JsonElement> mappings, out int omitted)
    {
        omitted = 0;
        var clashes = new List<WhyNotFeature>();
        if (operands.ValueKind != JsonValueKind.Object ||
            !operands.TryGetProperty("required", out var reqList) || reqList.ValueKind != JsonValueKind.Array ||
            !operands.TryGetProperty("actual", out var actList) || actList.ValueKind != JsonValueKind.Array)
            return clashes;

        var actualByPath = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var item in actList.EnumerateArray())
        {
            var feature = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("feature", out var inner) ? inner : item;
            var pathParts = ObjectLabels(feature, "path", mappings);
            if (pathParts.Count == 0) continue;
            var path = string.Join("/", pathParts);
            if (!actualByPath.TryGetValue(path, out var values))
            {
                values = [];
                actualByPath[path] = values;
            }
            foreach (var value in ObjectLabels(feature, "values", mappings))
                if (!values.Contains(value, StringComparer.Ordinal)) values.Add(value);
        }

        var seen = new HashSet<(string Path, string Required, string Actual)>();
        foreach (var item in reqList.EnumerateArray())
        {
            JsonElement feature = item;
            string? polarity = null;
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("feature", out var featureElement))
            {
                feature = featureElement;
                polarity = Str(item, "polarity");
            }
            var pathParts = ObjectLabels(feature, "path", mappings);
            if (pathParts.Count == 0) continue;
            var path = string.Join("/", pathParts);
            var reqValues = ObjectLabels(feature, "values", mappings);
            if (!actualByPath.TryGetValue(path, out var actValues)) continue;
            WhyNotFeature? clash = null;
            if (polarity == "excluded")
            {
                if (reqValues.Count > 0 && actValues.Any(v => reqValues.Contains(v, StringComparer.Ordinal)))
                    clash = new WhyNotFeature(path, "not " + string.Join("|", reqValues), string.Join("|", actValues));
                else if (reqValues.Count == 0)
                    clash = new WhyNotFeature(path, "absent", actValues.Count > 0 ? string.Join("|", actValues) : "present");
            }
            else if (reqValues.Count > 0 && actValues.Count > 0 &&
                     !reqValues.Any(v => actValues.Contains(v, StringComparer.Ordinal)))
            {
                clash = new WhyNotFeature(path, string.Join("|", reqValues), string.Join("|", actValues));
            }
            if (clash is null || !seen.Add((clash.Path, clash.Required, clash.Actual))) continue;
            if (clashes.Count == WhyNotLimits.MaxFeatures) { omitted++; continue; }
            clashes.Add(clash);
        }
        return clashes;
    }

    private static List<string> ObjectLabels(JsonElement feature, string name, Dictionary<(string, string), JsonElement> mappings) =>
        feature.ValueKind == JsonValueKind.Object && feature.TryGetProperty(name, out var refs) &&
        refs.ValueKind == JsonValueKind.Array
            ? refs.EnumerateArray().Where(r => Str(r, "kind") is not null && Str(r, "key") is not null)
                .Select(r => Label(ToObject(Str(r, "kind")!, Str(r, "key")!, mappings))).ToList()
            : [];

    private static List<RejectionTraceUnmetEnvironment> UnmetOf(
        JsonElement operands, Dictionary<(string, string), JsonElement> mappings, out int omitted)
    {
        omitted = 0;
        var result = new List<RejectionTraceUnmetEnvironment>();
        if (operands.ValueKind != JsonValueKind.Object || !operands.TryGetProperty("unmet", out var all) ||
            all.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in all.EnumerateArray())
        {
            if (result.Count == RejectionTraceLimits.UnmetEnvironmentCap) { omitted++; continue; }
            var environment = Obj(item, "environment");
            if (Str(environment, "kind") is not { } kind || Str(environment, "key") is not { } key ||
                Str(item, "side") is not { } side) continue;
            result.Add(new RejectionTraceUnmetEnvironment(ToObject(kind, key, mappings), side));
        }
        return result;
    }

    private static string UnmetSentence(
        RejectionTraceObject allomorph, IReadOnlyList<RejectionTraceUnmetEnvironment> unmet, int omitted)
    {
        var body = UnmetBody(allomorph, unmet, omitted);
        return char.ToUpperInvariant(body[0]) + body[1..] + ".";
    }

    /// <summary><c>allomorph X: environment E unmet on the left</c>, with a list for several environments.</summary>
    internal static string UnmetBody(
        RejectionTraceObject allomorph, IReadOnlyList<RejectionTraceUnmetEnvironment> unmet, int omitted)
    {
        var parts = unmet.Select(u => $"environment {Label(u.Environment)} unmet on the {SideText(u.Side)}");
        return $"allomorph {Label(allomorph)}: {string.Join("; ", parts)}" +
            (omitted > 0 ? $"; and {omitted.ToString(CultureInfo.InvariantCulture)} more" : string.Empty);
    }

    internal static string SideText(string side) => side == "both" ? "left and right" : side;

    /// <summary>A grammar object by its own canonical id when it resolves, else by its compiled key.</summary>
    internal static string Label(RejectionTraceObject value) =>
        value.Ids.FirstOrDefault(i => i.IsSubject)?.Id ?? ShortKey(value.Key);

    /// <summary>A compiled key as <c>kind:address</c>; any other key unchanged.</summary>
    private static string ShortKey(string key)
    {
        var parts = key.Split(':', 4);
        return parts.Length == 4 && parts[1].StartsWith("source-bytes", StringComparison.Ordinal) ? parts[3] : key;
    }

    private static IReadOnlyDictionary<string, string> Operands(
        string reason, JsonElement operands, Dictionary<(string, string), JsonElement> mappings)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (operands.ValueKind != JsonValueKind.Object) return result;
        foreach (var property in operands.EnumerateObject())
        {
            if (result.Count >= RejectionTraceLimits.OperandEntryCap) break;
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString()!,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                JsonValueKind.Null => "unavailable",
                _ => null,
            };
            if (value is null) continue;
            result[property.Name] = value.Length > RejectionTraceLimits.OperandValueCap
                ? value[..RejectionTraceLimits.OperandValueCap] : value;
        }
        if (operands.TryGetProperty("examples", out var examples) && examples.ValueKind == JsonValueKind.Array &&
            result.Count < RejectionTraceLimits.OperandEntryCap)
            result["examples"] = string.Join(", ", examples.EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!));
        // The features a compounding gate or lookup_features stop named are reference arrays, named here.
        var featureKeys = reason.EndsWith("_syntactic_features", StringComparison.Ordinal) ||
            reason.EndsWith("_productivity_features", StringComparison.Ordinal)
            ? new[] { "required", "actual" }
            : reason == "lookup_features"
                ? new[] { "features", "required", "actual" }
                : [];
        foreach (var name in featureKeys)
            if (FeatureList(operands, name, mappings) is { } features && result.Count < RejectionTraceLimits.OperandEntryCap)
                result[name] = features.Length > RejectionTraceLimits.OperandValueCap
                    ? features[..RejectionTraceLimits.OperandValueCap] + "…" : features;
        // A built surface is an object of value and kind, so it is not a scalar the loop above kept.
        if (operands.TryGetProperty("built", out var built) && built.ValueKind == JsonValueKind.Object &&
            Str(built, "value") is { } builtValue && result.Count < RejectionTraceLimits.OperandEntryCap)
            result["built"] = builtValue.Length > RejectionTraceLimits.OperandValueCap
                ? builtValue[..RejectionTraceLimits.OperandValueCap] : builtValue;
        return result;
    }

    private static RejectionTraceOutput ToOutput(JsonElement o, Dictionary<(string, string), JsonElement> mappings) =>
        new(o.GetProperty("outputId").GetInt32(), Str(o, "surface") ?? string.Empty, Int(o, "rootIndex"),
            Str(o, "projection") ?? "unknown",
            o.TryGetProperty("morphs", out var morphs) && morphs.ValueKind == JsonValueKind.Array
                ? morphs.EnumerateArray().Select(m => ToMorph(m, mappings)).ToList()
                : []);

    private static RejectionTraceMorph ToMorph(JsonElement m, Dictionary<(string, string), JsonElement> mappings)
    {
        RejectionTraceObject? Ref(string name) => m.TryGetProperty(name, out var r) && r.ValueKind == JsonValueKind.Object
            ? ToObject(Str(r, "kind")!, Str(r, "key")!, mappings) : null;
        var forms = m.TryGetProperty("forms", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Select(r => ToObject(Str(r, "kind")!, Str(r, "key")!, mappings)).ToList()
            : [];
        return new RejectionTraceMorph(Str(m, "kind") ?? "unknown", Ref("entry"), Ref("msa"), forms,
            Ref("inflectionType"), Str(m, "senseResolution") ?? "unavailable",
            Strings(m, "associatedSenseGuids").Select(ToCanonical).ToList());
    }

    private static RejectionTraceObject ToObject(
        string kind, string key, Dictionary<(string, string), JsonElement> mappings)
    {
        if (!mappings.TryGetValue((kind, key), out var mapping))
            return Unmapped(kind, key, "the capture carries no mapping for this object");
        var quality = Str(mapping, "quality") ?? "unavailable";
        var binding = Str(mapping, "bindingStatus") ?? "unavailable";
        var ids = new List<RejectionTraceId>();
        foreach (var source in mapping.GetProperty("sources").EnumerateArray())
        {
            var relation = Str(source, "relation")!;
            ids.Add(new RejectionTraceId(ToCanonical(Str(source, "guid")!), Str(source, "kind")!, relation,
                source.GetProperty("ordinal").GetInt64(), IsSubjectRelation(kind, relation)));
        }
        var subjectIds = ids.Where(i => i.IsSubject).Select(i => i.Id).Distinct(StringComparer.Ordinal).Count();
        var resolved = binding is "exact" or "multiple" && subjectIds == 1;
        var unknown = resolved ? null : binding switch
        {
            _ when subjectIds > 1 => "unknown: PanGloss bound several authored objects to this one and does not say which",
            "structural" => "unknown: a compiled object with no authored counterpart",
            "unavailable" => "unknown: PanGloss could not establish the authored source",
            _ => ids.Count > 0 ? "unknown: only related objects are bound, not this one" : "unknown: no authored source recorded",
        };
        return new RejectionTraceObject(kind, key, quality, binding, resolved, ids, unknown);
    }

    private static RejectionTraceObject Unmapped(string kind, string key, string why) =>
        new(kind, key, "unavailable", "unavailable", false, [], "unknown: " + why);

    private static bool IsSubjectRelation(string objectKind, string relation) => objectKind switch
    {
        "allomorph" => relation == "form_part",
        "slot" => relation == "slot",
        "rule" => relation is "authored" or "rule",
        "subrule" => relation is "authored" or "subrule",
        _ => relation == "authored",
    };

    private static string ToCanonical(string guid) =>
        CanonicalId.FromGuid(Guid.Parse(guid, CultureInfo.InvariantCulture)).ToString();

    private static JsonElement Obj(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Object ? value : default;

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static long? Num(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static List<string> Strings(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
            : [];

    private static RejectionTraceCount Count(JsonElement element, string name)
    {
        var count = Obj(element, name);
        return new RejectionTraceCount(Num(count, "value"), Str(count, "accuracy") ?? "unknown");
    }
}
