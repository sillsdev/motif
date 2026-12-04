using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Removes a phoneme, and with <paramref name="DropReferences"/> first takes it out of everything that uses it.</summary>
/// <param name="Phoneme">The phoneme to remove.</param>
/// <param name="DropReferences">Stage an explicit removal of the phoneme from each natural class, rule and environment that uses it.</param>
public sealed record RetirePhonemeIntent(CanonicalId Phoneme, bool DropReferences = false);

/// <summary>Parses the closed phoneme retire document.</summary>
public static class RetirePhonemeIntentParser
{
    /// <summary>Parses <c>{ phoneme }</c>.</summary>
    /// <exception cref="SIL.Motif.Contract.Parsing.ContractParseException">The document has unknown fields or a malformed id.</exception>
    public static RetirePhonemeIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "RetirePhoneme", "phoneme", "dropReferences");
        var drop = false;
        if (authored.TryGetProperty("dropReferences", out var flag))
            drop = flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean()
                : throw new SIL.Motif.Contract.Parsing.ContractParseException("'RetirePhoneme': 'dropReferences' must be a Boolean.");
        return new(SoundSystemIntentParsing.Id(authored, "phoneme"), drop);
    }
}

/// <summary>
/// Removes a phoneme, with the codes it owns, when no environment, natural class, rule or affix process uses it. An environment
/// uses it when its text writes any code of the phoneme, found by segmenting the text into codes (<see cref="PhonemeEnvironmentSegmenter"/>).
/// Otherwise nothing is removed and the message lists every user, so nothing is rewritten on the way and no meaning changes unseen.
/// With <c>dropReferences</c> each natural class, rule and environment that uses the phoneme gets its own staged edit first, and a
/// removal that would leave a rule side or an environment side empty fails the whole retire and names each.
/// </summary>
public static class RetirePhonemeComposer
{

    /// <summary>Composes the removal, or throws naming every user.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, RetirePhonemeIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var phoneme = ReferenceFieldLowering.Resolve<IPhPhoneme>(cache, intent.Phoneme, "RetirePhoneme");
        if (!SoundSystemAuthoring.FirstSet(cache).PhonemesOC.Contains(phoneme))
            throw new RetirePhonemeRefusal(RefusalCodes.PhonemeNotInInventory, FailureReason.NotFound,
                "The phoneme is not a phoneme of the first phoneme set. Next: read the sound inventory for the phoneme's id.",
                [new("phoneme", intent.Phoneme.Value, "not in the first phoneme set")]);
        var users = PhonemeUsers.References(cache, phoneme).Concat(PhonemeUsers.EnvironmentStrings(cache, phoneme))
            .DistinctBy(user => (user.Kind, user.Id)).OrderBy(user => user.Kind, StringComparer.Ordinal)
            .ThenBy(user => user.Id, StringComparer.Ordinal).ToArray();
        if (users.Length > 0 && intent.DropReferences) return PlanDrop(cache, phoneme, intent, mintId).Operations;
        if (users.Length > 0)
            throw new RetirePhonemeRefusal(RefusalCodes.PhonemeRetireInUse, FailureReason.Refused,
                $"Phoneme {intent.Phoneme.Value} is used by {users.Length} object(s), so it is not removed. " +
                "Next: repoint or remove each user first, merge the phoneme into another with compose-merge-phoneme, or pass dropReferences to stage " +
                "the removal of the phoneme from every class, rule and environment that uses it. Users (kind, id, text):" +
                string.Concat(users.Select(user => $"{Environment.NewLine}  {user.Kind} {user.Id} {user.Text}")),
                users.Select(user => new RetirePhonemeRefusal.Item(user.Kind, user.Id, user.Text)).ToArray());
        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the RetirePhoneme composer.");
        builder.Add(PhonemeDeleteOperationKinds.DeletePhonemes, intent.Phoneme, new { });
        return builder.Operations;
    }

    /// <summary>The staged operations of a drop and, for each rule, environment and natural class it changes, the text before and after.</summary>
    internal sealed record DropPlan(IReadOnlyList<OperationEnvelope> Operations, IReadOnlyList<ComposedRelatedObject> Changes);

    /// <summary>The changes <c>dropReferences</c> makes, for the compose response; empty when it is not set or nothing uses the phoneme.</summary>
    public static IReadOnlyList<ComposedRelatedObject> DropChanges(LcmCache cache, RetirePhonemeIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (!intent.DropReferences) return [];
        var phoneme = ReferenceFieldLowering.Resolve<IPhPhoneme>(cache, intent.Phoneme, "RetirePhoneme");
        var plan = PlanDrop(cache, phoneme, intent, null).Changes;
        var shrunk = phoneme.ReferringObjects.OfType<IPhNCSegments>().OrderBy(item => item.Guid)
            .Select(naturalClass => new NaturalClassMembershipChanges.Change(naturalClass,
                naturalClass.SegmentsRC.Where(member => member != phoneme).ToArray()))
            .Where(change => change.After.Count > 0).ToArray();
        return plan.Concat(NaturalClassMembershipChanges.Report(cache, shrunk)).ToArray();
    }

    private static DropPlan PlanDrop(LcmCache cache, IPhPhoneme phoneme, RetirePhonemeIntent intent, Func<CanonicalId>? mintId)
    {
        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the RetirePhoneme composer with dropReferences.");
        var id = intent.Phoneme;
        var staged = new List<OperationEnvelope>();
        var refused = new List<RetirePhonemeRefusal.Item>();
        var changes = new List<ComposedRelatedObject>();
        var handled = new HashSet<Guid>();

        foreach (var naturalClass in phoneme.ReferringObjects.OfType<IPhNCSegments>().OrderBy(item => item.Guid))
        {
            var classId = SoundSystemAuthoring.Id(naturalClass);
            var remaining = naturalClass.SegmentsRC.Where(member => member != phoneme).ToArray();
            if (remaining.Length == 0)
            {
                refused.Add(new("natural-class", classId.Value,
                    $"{Named(naturalClass)}: removing the phoneme leaves it with no members, so every rule and environment that uses it would stop matching; " +
                    $"users: {ClassUsers(cache, classId)}; add another member (compose-edit-natural-class) or retire the class"));
                continue;
            }
            staged.Add(builder.Add(PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments, classId, new { member = id.Value }));
            changes.Add(new("natural-class-drops", classId.Value, $"{Named(naturalClass)}: removed the phoneme from its members",
                [Members(cache, naturalClass.SegmentsRC), Members(cache, remaining)]));
        }

        foreach (var rule in cache.LangProject.PhonologicalDataOA.PhonRulesOS.OfType<IPhSegmentRule>())
        {
            var ruleId = SoundSystemAuthoring.Id(rule);
            var read = PhonologicalRuleReader.Read(rule);
            if (read is null) continue;
            var edit = WithoutPhoneme(read, id, out var emptied, out var touched);
            if (edit is null) continue;
            if (emptied.Count > 0 && emptied.All(side => side is "input" or "output"))
            {
                try
                {
                    var deletion = DeletePhonologicalRuleComposer.Build(cache, new(ruleId, rule.Name.BestAnalysisAlternative.Text ?? string.Empty));
                    builder.Operations.AddRange(deletion);
                    staged.AddRange(deletion);
                    handled.Add(rule.Guid);
                    changes.Add(new("rule-deletions", ruleId.Value,
                        $"{Named(rule)}: deleted, because removing the phoneme leaves its {string.Join(" and ", emptied)} empty", [RuleText(cache, read)]));
                }
                catch (InvalidOperationException exception)
                {
                    refused.Add(new("rule", ruleId.Value, $"{Named(rule)}: removing the phoneme leaves its {string.Join(" and ", emptied)} empty and the rule cannot be deleted ({exception.Message})"));
                }
                continue;
            }
            if (emptied.Count > 0)
            {
                refused.Add(new("rule", ruleId.Value, $"{Named(rule)}: removing the phoneme leaves its {string.Join(" and ", emptied)} empty; redesign the rule without it (compose-edit-phonological-rule) or retire the rule"));
                continue;
            }
            try
            {
                var guard = read.RightHandSides is { } sides ? new PhonologicalRuleParts(RightHandSides: sides) : null;
                var edits = EditPhonologicalRuleComposer.Build(cache, new EditPhonologicalRuleIntent(ruleId, edit, guard), mintId);
                builder.Operations.AddRange(edits);
                staged.AddRange(edits);
                handled.Add(rule.Guid);
                var after = read with
                {
                    Input = edit.Input ?? read.Input, Output = edit.Output ?? read.Output, Left = edit.Left ?? read.Left,
                    Right = edit.Right ?? read.Right, RightHandSides = edit.RightHandSides ?? read.RightHandSides,
                };
                changes.Add(new("rule-drops", ruleId.Value, $"{Named(rule)}: removed the phoneme from its {string.Join(", ", touched)}",
                    [RuleText(cache, read), RuleText(cache, after)]));
            }
            catch (InvalidOperationException exception)
            {
                refused.Add(new("rule", ruleId.Value, $"{Named(rule)}: {exception.Message}"));
            }
        }

        var index = EnvironmentIndexes(cache);
        var own = phoneme.CodesOS.SelectMany(code => code.Representation.AvailableWritingSystemIds
                .Select(ws => code.Representation.get_String(ws)?.Text))
            .Where(text => !string.IsNullOrEmpty(text)).Select(PhonemeUsers.Key).ToHashSet(StringComparer.Ordinal);
        var classes = cache.LangProject.PhonologicalDataOA.NaturalClassesOS;
        foreach (var environment in cache.LangProject.PhonologicalDataOA.EnvironmentsOS)
        {
            var text = environment.StringRepresentation?.Text;
            var environmentId = SoundSystemAuthoring.Id(environment);
            if (string.IsNullOrWhiteSpace(text))
            {
                if (phoneme.ReferringObjects.Any(user => user is IPhContextOrVar c && c.Rule == environment))
                    refused.Add(new("environment", environmentId.Value, $"{Named(environment)}: holds the phoneme in typed contexts but has no text to rewrite; delete or retype the environment"));
                continue;
            }
            var pick = index.Select(one => PhonemeEnvironmentSegmenter.Segment(cache, text, one))
                .FirstOrDefault(seg => seg.Left.Concat(seg.Right).Any(piece => piece.Phoneme == phoneme || (piece.Kind == "unmatched" && own.Contains(PhonemeUsers.Key(piece.Text)))));
            if (pick is null) continue;
            bool Gone(PhonemeEnvironmentSegmenter.Piece piece) => piece.Phoneme == phoneme || (piece.Kind == "unmatched" && own.Contains(PhonemeUsers.Key(piece.Text)));
            var emptySides = new List<string>();
            var sides = new List<PhonemeEnvironmentSegmenter.Piece[]>();
            foreach (var (side, name) in new[] { (pick.Left, "left"), (pick.Right, "right") })
            {
                var kept = side.Where(piece => !Gone(piece)).ToArray();
                if (kept.Length < side.Count && !kept.Any(piece => piece.Kind is "phoneme" or "class" or "unmatched")) emptySides.Add(name);
                sides.Add(kept);
            }
            if (emptySides.Count > 0)
            {
                refused.Add(new("environment", environmentId.Value, $"{Named(environment)} '{text.Trim()}': removing the phoneme leaves its {string.Join(" and ", emptySides)} side with nothing but boundaries; retype or delete the environment"));
                continue;
            }
            var stray = sides.SelectMany(side => side).FirstOrDefault(piece => piece.Kind == "unmatched");
            if (stray is not null)
            {
                refused.Add(new("environment", environmentId.Value, $"{Named(environment)} '{text.Trim()}': holds '{stray.Text}', which is no phoneme code, class or boundary, so the rest cannot be rewritten; retype the environment"));
                continue;
            }
            try
            {
                var left = RewriteEnvironmentsComposer.Contexts(sides[0], classes);
                var right = RewriteEnvironmentsComposer.Contexts(sides[1], classes);
                AuthorEnvironmentComposer.RequireWordBoundaryOnly(left);
                AuthorEnvironmentComposer.RequireWordBoundaryOnly(right);
                var pattern = AuthorEnvironmentComposer.RenderPattern(cache, left, right);
                staged.Add(builder.Add(PhEnvironmentStringRepresentationOperationKinds.Set, environmentId, new
                {
                    ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs), text = pattern,
                    left = AuthorEnvironmentComposer.ContextPayload(left), right = AuthorEnvironmentComposer.ContextPayload(right),
                }));
                handled.Add(environment.Guid);
                changes.Add(new("environment-drops", environmentId.Value, $"{Named(environment)}: removed the phoneme's code(s)", [text.Trim(), pattern]));
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
            {
                refused.Add(new("environment", environmentId.Value, $"{Named(environment)} '{text.Trim()}': cannot be rewritten without the phoneme ({exception.Message})"));
            }
        }

        foreach (var referrer in phoneme.ReferringObjects.Where(item => !ReferenceEquals(item, phoneme)))
        {
            if (referrer is IPhNCSegments) continue;
            if (referrer is IPhContextOrVar { Rule: { } home } && handled.Contains(home.Guid)) continue;
            var (kind, owner) = ReferrerHome(referrer);
            var ownerId = SoundSystemAuthoring.Id(owner).Value;
            if (!refused.Any(item => item.Kind == kind && item.Id == ownerId))
                refused.Add(new(kind, ownerId, $"{Named(owner)}: this use of the phoneme is one retire cannot remove (a rule Motif cannot read back, an affix process or another kind of context); edit or delete it first"));
        }
        if (refused.Count > 0)
            throw new RetirePhonemeRefusal(RefusalCodes.PhonemeRetireDropRefused, FailureReason.Refused,
                $"Dropping the references to phoneme {id.Value} would leave {refused.Count} object(s) invalid or cannot be done, so nothing is staged. " +
                "Next: fix each one below (edit the rule or environment, add a class member, or retire it), then run compose-retire-phoneme again. Objects (kind, id, reason):" +
                string.Concat(refused.Select(item => $"{Environment.NewLine}  {item.Kind} {item.Id} {item.Text}")),
                refused);
        builder.Add(PhonemeDeleteOperationKinds.DeletePhonemes, id, new { }, requires: staged);
        return new(builder.Operations, changes);
    }

    private static string ClassUsers(LcmCache cache, CanonicalId classId)
    {
        IReadOnlyList<ComposedRelatedObject> users;
        try { users = EditNaturalClassComposer.ReadAffectedUsers(cache, classId); }
        catch (InvalidOperationException) { users = []; }
        return users.Count == 0 ? "none" : string.Join(", ", users.Select(user => $"{user.Kind} {user.Id} {user.Name}"));
    }

    private static string Members(LcmCache cache, IEnumerable<IPhPhoneme> members) =>
        "[" + string.Join(" ", members.Select(member => Label(cache, member))) + "]";

    private static string Label(LcmCache cache, IPhPhoneme phoneme) =>
        phoneme.CodesOS.Select(code => code.Representation.get_String(cache.DefaultVernWs)?.Text)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? SoundSystemAuthoring.Id(phoneme).Value;

    private static string RuleText(LcmCache cache, AuthorPhonologicalRuleIntent rule)
    {
        string Phoneme(CanonicalId id) => SoundSystemAuthoring.RequirePhoneme(cache, id) is { } found ? Label(cache, found) : id.Value;
        string Class(CanonicalId id) => ReferenceFieldLowering.Resolve<IPhNaturalClass>(cache, id, "RetirePhoneme")
            .Abbreviation.BestAnalysisAlternative.Text is { Length: > 0 } abbreviation ? $"[{abbreviation}]" : id.Value;
        string Items(IEnumerable<PhonologicalRuleItem> items) => string.Join(" ", items.Select(item =>
            item.Phoneme is { } p ? Phoneme(p) : item.NaturalClass is { } c ? Class(c) : "?"));
        string Contexts(IEnumerable<EnvironmentContext> contexts) => string.Join(" ", contexts.Select(context =>
            context.Phoneme is { } p ? Phoneme(p) : context.NaturalClass is { } c ? Class(c)
            : context.Boundary == "word" ? "#" : context.Boundary == "morpheme" ? "+" : "?"));
        string Outcome(IEnumerable<PhonologicalRuleItem> output, IEnumerable<EnvironmentContext> left, IEnumerable<EnvironmentContext> right) =>
            $"{Items(output)} / {Contexts(left)} _ {Contexts(right)}";
        var outcomes = rule.RightHandSides is { Count: > 0 } sides
            ? string.Join(" | ", sides.Select(side => Outcome(side.Output, side.Left, side.Right)))
            : Outcome(rule.Output, rule.Left, rule.Right);
        return $"{Items(rule.Input)} -> {outcomes}";
    }

    private static (string Kind, ICmObject Owner) ReferrerHome(ICmObject referrer)
    {
        var home = referrer is IPhContextOrVar context ? context.Rule : null;
        for (var owner = home ?? referrer; owner is not null; owner = owner.Owner)
            switch (owner)
            {
                case IPhSegmentRule: return ("rule", owner);
                case IPhEnvironment: return ("environment", owner);
                case IMoAffixProcess: return ("affix-process", owner);
            }
        return (referrer.ClassName, referrer);
    }

    private static string Named(ICmObject item) => item switch
    {
        IPhSegmentRule rule => EditPhonemeComposer.Named(rule.Name.BestAnalysisAlternative.Text, rule.Guid),
        IPhEnvironment environment => EditPhonemeComposer.Named(environment.Name.BestAnalysisAlternative.Text, environment.Guid),
        _ => EditPhonemeComposer.Named(item.ShortName, item.Guid),
    };

    private static IReadOnlyList<PhonemeEnvironmentSegmenter.CodeIndex> EnvironmentIndexes(LcmCache cache) =>
        SoundSystemAuthoring.FirstSet(cache).PhonemesOC.SelectMany(unit => unit.CodesOS)
            .SelectMany(code => code.Representation.AvailableWritingSystemIds).Distinct()
            .Select(ws => PhonemeEnvironmentSegmenter.Index(cache, ws, ws)).ToArray();

    // The parts of the rule that change when the phoneme is taken out, or null when it names the phoneme nowhere.
    private static PhonologicalRuleParts? WithoutPhoneme(AuthorPhonologicalRuleIntent rule, CanonicalId phoneme, out List<string> emptied, out List<string> touched)
    {
        emptied = [];
        var changedSides = new List<string>();
        touched = changedSides;
        var gone = phoneme.Value;
        IReadOnlyList<PhonologicalRuleItem>? Items(IReadOnlyList<PhonologicalRuleItem> items, string side, List<string> into)
        {
            var kept = items.Where(item => item.Phoneme?.Value != gone).ToArray();
            if (kept.Length == items.Count) return null;
            changedSides.Add(side);
            if (kept.Length == 0) into.Add(side);
            return kept;
        }
        IReadOnlyList<EnvironmentContext>? Contexts(IReadOnlyList<EnvironmentContext> contexts, string side, List<string> into)
        {
            var kept = contexts.Where(context => context.Phoneme?.Value != gone).ToArray();
            if (kept.Length == contexts.Count) return null;
            changedSides.Add(side);
            if (!kept.Any(context => context.Boundary is null && context.BoundaryMarker is null)) into.Add(side);
            return kept;
        }
        var input = Items(rule.Input, "input", emptied);
        if (rule.RightHandSides is { } outcomes)
        {
            var changed = false;
            var next = new List<PhonologicalRuleOutcome>();
            for (var number = 0; number < outcomes.Count; number++)
            {
                var outcome = outcomes[number];
                var label = outcomes.Count > 1 ? $" (outcome {number + 1})" : "";
                var output = Items(outcome.Output, "output" + label, emptied);
                var left = Contexts(outcome.Left, "left context" + label, emptied);
                var right = Contexts(outcome.Right, "right context" + label, emptied);
                changed |= output is not null || left is not null || right is not null;
                next.Add(outcome with { Output = output ?? outcome.Output, Left = left ?? outcome.Left, Right = right ?? outcome.Right });
            }
            return input is null && !changed ? null : new(Input: input, RightHandSides: next);
        }
        var singleOutput = Items(rule.Output, "output", emptied);
        var singleLeft = Contexts(rule.Left, "left context", emptied);
        var singleRight = Contexts(rule.Right, "right context", emptied);
        return input is null && singleOutput is null && singleLeft is null && singleRight is null ? null
            : new(Input: input, Output: singleOutput, Left: singleLeft, Right: singleRight);
    }
}

/// <summary>
/// A refusal of a phoneme retire. The facts carry every object (kind, id, text) as JSON under <c>objects</c>, which the failure
/// envelope writes as <c>detail.objects[]</c>.
/// </summary>
public sealed class RetirePhonemeRefusal : ProposalRefusalException
{
    /// <summary>One object that blocks the retire: its kind, id and the reason or text that names it.</summary>
    public sealed record Item(string Kind, string Id, string Text);

    internal RetirePhonemeRefusal(string code, FailureReason reason, string message, IReadOnlyList<Item> objects)
        : base(code, reason, message, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["objectCount"] = objects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["objects"] = JsonSerializer.Serialize(objects.Select(item => new { kind = item.Kind, id = item.Id, text = item.Text })),
        })
    {
    }
}
