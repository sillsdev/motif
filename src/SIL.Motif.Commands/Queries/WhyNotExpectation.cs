using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries;

/// <summary>One expected morpheme as a person wrote it: an id or a name, and the allomorph id that pins its form, if any.</summary>
/// <param name="Text">An <c>entry:msa</c> pair, one Motif id of an entry, sense, analysis or allomorph, or a name <c>form</c> or <c>form:gloss</c>.</param>
internal sealed record ExpectedMorpheme(string Text);

/// <summary>One expected morph sequence as written: positions in surface order, each offering one or more choices.</summary>
internal sealed record ExpectedSequence(IReadOnlyList<IReadOnlyList<ExpectedMorpheme>> Positions);

/// <summary>
/// Reads an <c>--expect</c> candidate as a person writes it, in the vocabulary of every other Motif read: <c>,</c> between
/// positions, <c>|</c> between choices at a position, and for each choice a Motif id (entry, sense, analysis or allomorph),
/// an <c>entry:msa</c> pair, or a name, <c>form</c> or <c>form:gloss</c>.
/// It then maps each choice to the FieldWorks identity the parser's why-not takes, so no <c>grammar.xml</c> id is ever typed.
/// </summary>
internal static class WhyNotExpectation
{
    /// <summary>The most positions one candidate may have.</summary>
    internal const int MaxPositions = 32;

    /// <summary>The most choices one position may offer.</summary>
    internal const int MaxChoices = 16;

    /// <summary>Reads a candidate's spelling, or says in one sentence what is wrong with it.</summary>
    internal static bool TryParse(string spec, out ExpectedSequence? sequence, out string error)
    {
        sequence = null;
        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "A candidate is empty.";
            return false;
        }
        var texts = spec.Trim().Split(',');
        if (texts.Length > MaxPositions)
        {
            error = $"A candidate has {texts.Length.ToString(CultureInfo.InvariantCulture)} positions; the most is {MaxPositions}.";
            return false;
        }
        var positions = new List<IReadOnlyList<ExpectedMorpheme>>();
        for (var index = 0; index < texts.Length; index++)
        {
            var offered = texts[index].Split('|');
            if (offered.Length > MaxChoices)
            {
                error = $"Position {index.ToString(CultureInfo.InvariantCulture)} offers {offered.Length.ToString(CultureInfo.InvariantCulture)} choices; the most is {MaxChoices}.";
                return false;
            }
            var choices = new List<ExpectedMorpheme>();
            foreach (var text in offered)
            {
                if (text.Trim().Length == 0)
                {
                    error = $"Position {index.ToString(CultureInfo.InvariantCulture)} of '{spec}': a choice is empty.";
                    return false;
                }
                choices.Add(new ExpectedMorpheme(text.Trim()));
            }
            positions.Add(choices);
        }
        sequence = new ExpectedSequence(positions);
        error = string.Empty;
        return true;
    }

    /// <summary>Maps every choice of every candidate to the entry and analysis guids the parser takes, or the refusal for the first that cannot be.</summary>
    internal static (IReadOnlyList<WhyNotCandidate>? Candidates, Refusal? Refusal) Resolve(
        IReadOnlyList<ExpectedSequence> sequences, LexiconForms forms, IEnumerable<LexiconAnalysis> analyses, string? glossWritingSystem)
    {
        var glosses = analyses.GroupBy(row => row.Msa, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().FirstGlossIn(glossWritingSystem), StringComparer.OrdinalIgnoreCase);
        var resolved = new List<WhyNotCandidate>();
        foreach (var sequence in sequences)
        {
            var positions = new List<IReadOnlyList<WhyNotChoice>>();
            foreach (var position in sequence.Positions)
            {
                var choices = new List<WhyNotChoice>();
                foreach (var morpheme in position)
                {
                    var found = ResolveOne(morpheme, forms, glosses);
                    if (found.Refusal is not null) return (null, found.Refusal);
                    choices.Add(found.Choice!);
                }
                positions.Add(choices);
            }
            var (collapsed, refusal) = CollapseCircumfixes(positions, forms);
            if (refusal is not null) return (null, refusal);
            resolved.Add(new WhyNotCandidate(collapsed!));
        }
        return (resolved, null);
    }

    // A reading lists a circumfix twice (left and right halves), while the parser expects one morpheme position.
    private static (IReadOnlyList<IReadOnlyList<WhyNotChoice>>? Positions, Refusal? Refusal) CollapseCircumfixes(
        List<IReadOnlyList<WhyNotChoice>> positions, LexiconForms forms)
    {
        bool IsCircumfix(WhyNotChoice choice) =>
            choice.EntryGuid is { } entryGuid &&
            string.Equals(forms.Entry(entryGuid)?.MorphType, "circumfix", StringComparison.OrdinalIgnoreCase);

        string NameOf(string entryGuid) =>
            forms.Entry(entryGuid) is { } entry ? Label(entry) : Canonical(entryGuid);

        var singleCounts = new Dictionary<(string Entry, string Msa), int>(
            EqualityComparer<(string, string)>.Default);
        foreach (var position in positions)
        {
            if (position.Count != 1 || !IsCircumfix(position[0])) continue;
            var key = (position[0].EntryGuid!, position[0].MsaGuid!);
            var count = singleCounts.GetValueOrDefault(key) + 1;
            if (count > 2)
                return (null, new Refusal(RefusalCodes.ExplainExpectInvalid, FailureReason.InvalidArgument,
                    $"Circumfix '{NameOf(key.Item1)}' appears {count.ToString(CultureInfo.InvariantCulture)} times in one --expect candidate; a circumfix has only two halves. Write it once or twice."));
            singleCounts[key] = count;
        }

        var seenMultiCircumfixes = new HashSet<(string Entry, string Msa)>();
        foreach (var position in positions)
        {
            if (position.Count <= 1) continue;
            foreach (var choice in position)
            {
                if (!IsCircumfix(choice)) continue;
                var key = (choice.EntryGuid!, choice.MsaGuid!);
                if (singleCounts.ContainsKey(key) || !seenMultiCircumfixes.Add(key))
                    return (null, new Refusal(RefusalCodes.ExplainExpectInvalid, FailureReason.InvalidArgument,
                        $"Circumfix '{NameOf(key.Item1)}' appears in a multi-choice '|' position and elsewhere in the same --expect candidate. Write the circumfix once, or split the alternatives into separate --expect values."));
            }
        }

        var seen = new HashSet<(string Entry, string Msa)>();
        var collapsed = new List<IReadOnlyList<WhyNotChoice>>(positions.Count);
        foreach (var position in positions)
        {
            if (position.Count == 1 && IsCircumfix(position[0]))
            {
                var key = (position[0].EntryGuid!, position[0].MsaGuid!);
                if (!seen.Add(key)) continue;
            }
            collapsed.Add(position);
        }
        return (collapsed, null);
    }

    private readonly record struct One(WhyNotChoice? Choice, Refusal? Refusal);

    private static One ResolveOne(ExpectedMorpheme morpheme, LexiconForms forms, Dictionary<string, string?> glosses)
    {
        var text = morpheme.Text;
        (LexiconEntry Entry, string Msa)? pick;
        if (FormsMorphemeResolver.TryPair(text, out var entryText, out var msaText))
        {
            var owner = forms.OwnerOfMsa(msaText);
            if (owner is not null && string.Equals(owner.Guid, entryText, StringComparison.OrdinalIgnoreCase))
                pick = (owner, msaText);
            else if (owner is not null && forms.Entry(entryText) is { } variant &&
                     VariantMsasOf(variant, forms).Any(msa => string.Equals(msa, msaText, StringComparison.OrdinalIgnoreCase)))
                pick = (variant, msaText);
            else
                return Fail(Unresolved(text, $"'{text}' is not an analysis of that entry in the project."));
        }
        else if (FormsMorphemeResolver.TryGuid(text, out var guid))
        {
            var viaId = ById(guid, forms, glosses, text);
            if (viaId.Refusal is not null) return Fail(viaId.Refusal);
            pick = viaId.Pick;
        }
        else
        {
            var viaName = ByName(text, forms, glosses);
            if (viaName.Refusal is not null) return Fail(viaName.Refusal);
            pick = viaName.Pick;
        }
        var (entry, msa) = pick!.Value;
        return new One(new WhyNotChoice(null, entry.Guid.ToLowerInvariant(), msa.ToLowerInvariant()), null);
    }

    private static One Fail(Refusal refusal) => new(null, refusal);

    private readonly record struct Picked((LexiconEntry Entry, string Msa)? Pick, Refusal? Refusal);

    private static Picked ById(string guid, LexiconForms forms, Dictionary<string, string?> glosses, string text)
    {
        if (forms.OwnerOfMsa(guid) is { } msaOwner) return new Picked((msaOwner, guid), null);
        var entry = forms.Entry(guid)
            ?? forms.Entries.FirstOrDefault(item => item.Senses?.Any(sense => string.Equals(sense.Sense, guid, StringComparison.OrdinalIgnoreCase)) == true)
            ?? forms.Entries.FirstOrDefault(item => item.AllomorphIds?.Contains(guid, StringComparer.OrdinalIgnoreCase) == true);
        if (entry is null)
            return new Picked(null, Unresolved(text, $"No entry, sense, analysis or allomorph has the id '{text}' in the project."));
        if (forms.Entry(guid) is null && entry.Senses?.Any(sense => string.Equals(sense.Sense, guid, StringComparison.OrdinalIgnoreCase)) == true)
            return entry.Senses.First(sense => string.Equals(sense.Sense, guid, StringComparison.OrdinalIgnoreCase)).Msa is { } senseMsa
                ? new Picked((entry, senseMsa), null)
                : new Picked(null, Unresolved(text, $"The sense '{text}' names no analysis, so it names no morpheme."));
        return OfCandidates(text, [.. AnalysesOf(entry, forms)], glosses);
    }

    private static Picked ByName(string text, LexiconForms forms, Dictionary<string, string?> glosses)
    {
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var form = colon > 0 ? text[..colon] : text;
        var gloss = colon > 0 ? text[(colon + 1)..].Trim() : null;
        if (gloss is { Length: 0 }) gloss = null;
        var wanted = FormsMorphemeResolver.Bare(form);
        var candidates = new List<(LexiconEntry Entry, string Msa)>();
        foreach (var entry in forms.Entries.OrderBy(item => Guid.TryParse(item.Guid, out var parsed) ? parsed : Guid.Empty))
        {
            var forEntry = entry.HeadWord.Length > 0 ? entry.Forms.Prepend(entry.HeadWord) : entry.Forms;
            if (!forEntry.Any(item => string.Equals(FormsMorphemeResolver.Bare(item), wanted, StringComparison.Ordinal))) continue;
            candidates.AddRange(AnalysesOf(entry, forms));
        }
        if (candidates.Count == 0)
            return new Picked(null, Unresolved(text, $"No entry in the project has the form '{form}'."));
        if (gloss is not null)
        {
            var normalized = gloss.Normalize(NormalizationForm.FormC);
            var matching = candidates.Where(item => glosses.GetValueOrDefault(item.Msa) is { } known &&
                string.Equals(known.Normalize(NormalizationForm.FormC), normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count == 0)
                return new Picked(null, Unresolved(text, $"'{form}' has no analysis glossed '{gloss}': " +
                    string.Join("; ", candidates.Take(FormsMorphemeResolver.MaxListed).Select(item => Describe(item.Entry, item.Msa, glosses))) + "."));
            candidates = matching;
        }
        return OfCandidates(text, candidates.DistinctBy(item => (item.Entry.Guid.ToLowerInvariant(), item.Msa.ToLowerInvariant())).ToList(), glosses);
    }

    // A sense-less entry uses its own analyses and direct component analyses with its own entry guid.
    private static IEnumerable<(LexiconEntry Entry, string Msa)> AnalysesOf(LexiconEntry entry, LexiconForms forms)
    {
        var own = entry.Msas.Select(msa => msa.Msa);
        var msas = entry.Senses is { Count: > 0 } ? own : own.Concat(VariantMsasOf(entry, forms));
        return msas.Distinct(StringComparer.OrdinalIgnoreCase).Select(msa => (entry, msa));
    }

    private static IEnumerable<string> VariantMsasOf(LexiconEntry entry, LexiconForms forms)
    {
        if (entry.Senses is { Count: > 0 } || entry.VariantTargets is not { Count: > 0 }) return [];
        var found = new List<string>();
        foreach (var target in entry.VariantTargets)
        {
            if (string.Equals(target, entry.Guid, StringComparison.OrdinalIgnoreCase)) continue;
            if (forms.Entry(target) is { } mainEntry)
                found.AddRange(mainEntry.Msas.Select(msa => msa.Msa));
            else if (forms.SenseTarget(target) is { } senseTarget)
                found.Add(senseTarget.Msa);
        }
        return found.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static Picked OfCandidates(string text, List<(LexiconEntry Entry, string Msa)> candidates, Dictionary<string, string?> glosses)
    {
        if (candidates.Count == 0) return new Picked(null, Unresolved(text, $"'{text}' names an entry with no analysis."));
        if (candidates.Count == 1) return new Picked(candidates[0], null);
        var shown = candidates.Take(FormsMorphemeResolver.MaxListed).Select(item => Describe(item.Entry, item.Msa, glosses)).ToArray();
        var more = candidates.Count > shown.Length ? $" and {(candidates.Count - shown.Length).ToString(CultureInfo.InvariantCulture)} more" : string.Empty;
        const string next = "Name one by its entry:msa ids, or add its gloss as form:gloss.";
        return new Picked(null, new Refusal(RefusalCodes.ExplainMorphemeAmbiguous, FailureReason.InvalidArgument,
            $"'{text}' matches {candidates.Count.ToString(CultureInfo.InvariantCulture)} analyses: {string.Join("; ", shown)}{more}. {next}",
            new Dictionary<string, string> { ["morpheme"] = text, ["next"] = next }));
    }

    private static string Describe(LexiconEntry entry, string msa, Dictionary<string, string?> glosses) =>
        $"{Label(entry)}:{glosses.GetValueOrDefault(msa) ?? "?"} = {Canonical(entry.Guid)}:{Canonical(msa)}";

    private static string Label(LexiconEntry entry) => entry.HeadWord.Length > 0 ? entry.HeadWord : Canonical(entry.Guid);

    private static string Canonical(string guid) =>
        Guid.TryParse(guid, out var parsed) ? CanonicalId.FromGuid(parsed).ToString() : guid;

    private static Refusal Unresolved(string spec, string message)
    {
        const string next = "Find ids with `motif query entries --project <fwdata> --select id,headword,+forms`, then give entry:msa ids, a form, or form:gloss.";
        return new Refusal(RefusalCodes.ExplainMorphemeUnresolved, FailureReason.NotFound, message + " Next: " + next,
            new Dictionary<string, string> { ["morpheme"] = spec, ["next"] = next });
    }
}
