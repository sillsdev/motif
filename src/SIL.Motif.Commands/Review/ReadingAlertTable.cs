using System.Text;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.HandAnalysis;

namespace SIL.Motif.Commands.Review;

/// <summary>Gives every reading change of a Trial its id, its signature group and, when it earns one, its Alert.</summary>
internal static class ReadingAlertTable
{
    /// <summary>The share of the measured words that parsed before which may double without an Alert.</summary>
    internal const double DefaultSlop = 0.01;

    /// <summary>The Alerts, and the kind each changed Reading's id raised.</summary>
    /// <param name="Alerts">The summary and every Alert row.</param>
    /// <param name="ByChange">The kind of Alert by change id; a change with no Alert is absent.</param>
    internal sealed record Result(ReadingAlerts Alerts, IReadOnlyDictionary<string, string> ByChange);

    /// <summary>
    /// Raises the Alerts of <paramref name="forms"/>. A word's opinions are looked up by its text in NFD, whatever
    /// form the Trial and the project spell it in.
    /// </summary>
    /// <param name="forms">The measured words' reading changes.</param>
    /// <param name="parsedBefore">The measured words that parsed before the change: the denominator of the doubled share.</param>
    /// <param name="opinions">What people and the assistant have said about a word, by its text in NFD.</param>
    /// <param name="misspelled">Whether the Motif store marks a word, by its text in NFD, as a misspelling or a non-word.</param>
    /// <param name="slop">The doubled share at or under which newly doubled words raise no Alert.</param>
    /// <param name="answerTargets">The change ids and group ids Answers name; null when there are none to check.</param>
    /// <param name="answeredWords">The words, in NFD, that an Answer in the open Proposal already speaks for; null when none.</param>
    /// <param name="canaryWords">The words, in NFD, the Trial measured only as its canary; any change to one raises <see cref="ReadingAlertKinds.CanaryChanged"/>.</param>
    internal static Result Evaluate(IReadOnlyList<ReadingDeltaForm> forms, long parsedBefore, Func<string, WordOpinions> opinions,
        Func<string, bool> misspelled, double slop = DefaultSlop, IReadOnlyCollection<string>? answerTargets = null,
        IReadOnlySet<string>? answeredWords = null, IReadOnlySet<string>? canaryWords = null)
    {
        ArgumentNullException.ThrowIfNull(forms);
        ArgumentNullException.ThrowIfNull(opinions);
        ArgumentNullException.ThrowIfNull(misspelled);
        var raised = new List<ReadingAlert>();
        var doubledWords = new HashSet<string>(StringComparer.Ordinal);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            var nfd = form.Word.Normalize(NormalizationForm.FormD);
            var changes = Changes(form).ToArray();
            foreach (var change in changes)
            {
                present.Add(change.Id);
                present.Add(change.Group);
            }
            if (changes.Length == 0) continue;
            var word = opinions(nfd);
            var gone = misspelled(nfd) || word.SpellingIncorrect;
            var answered = gone || answeredWords?.Contains(nfd) == true || !word.HumanApproved.IsDefaultOrEmpty || EveryReadingApproved(form, word);
            // Not slop: a word with an Answer (someone looked) or one an approved pattern accepts.
            if (!answered && form.Classes.Contains(ReadingDeltaClasses.Doubled) && form.Pattern is not { Accepts: true }) doubledWords.Add(form.Word);
            var mechanisms = Mechanisms(form);
            var canary = canaryWords?.Contains(nfd) == true;
            foreach (var change in changes)
            {
                if (Kind(form, change, word, gone) is { } kind)
                    raised.Add(new ReadingAlert(form.Word, change.Id, change.Group, kind, mechanisms.GetValueOrDefault(change.Id)));
                // A canary change is also told, so a lost approved Reading still counts as a Regression.
                if (canary)
                    raised.Add(new ReadingAlert(form.Word, change.Id, change.Group, ReadingAlertKinds.CanaryChanged, mechanisms.GetValueOrDefault(change.Id)));
            }
        }
        var share = parsedBefore == 0 ? 0 : (double)doubledWords.Count / parsedBefore;
        if (share <= slop) raised.RemoveAll(alert => alert.Kind == ReadingAlertKinds.NewlyDoubled);
        foreach (var target in (answerTargets ?? []).Order(StringComparer.Ordinal))
            if (!present.Contains(target)) raised.Add(new ReadingAlert("", target, "", ReadingAlertKinds.AnswersUnused));
        var counts = ReadingAlertKinds.All.ToDictionary(kind => kind.Name, kind => (long)raised.Count(alert => alert.Kind == kind.Name),
            StringComparer.Ordinal);
        var regressions = raised.Count(alert => ReadingAlertKinds.Find(alert.Kind)!.Regression);
        var summary = new ReadingAlertSummary(raised.Count, regressions, counts, doubledWords.Count, parsedBefore, share, slop);
        // Two spellings of one NFD word share a change id; the first kind raised stays.
        var byChange = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var alert in raised.Where(alert => alert.Word.Length > 0)) byChange.TryAdd(alert.ChangeId, alert.Kind);
        return new Result(new ReadingAlerts(summary, raised), byChange);
    }

    /// <summary>One reading change of a word, as the Alert rules read it.</summary>
    private sealed record Change(string Id, string Group, string Side, ReadingSignature Signature, ReadingSignature? After);

    // The class of each change of a word, by change id: the manifest's class, refined for display.
    private static Dictionary<string, string> Mechanisms(ReadingDeltaForm form)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (readings, side, other) in new[]
            { (form.Retired, ReadingChangeIds.Retired, form.Added), (form.Added, ReadingChangeIds.Added, form.Retired) })
        {
            var ordered = readings.Select(item => item.Signature).ToArray();
            var otherSignatures = other.Select(item => item.Signature).ToArray();
            var classes = ReadingMechanisms.ClassifyWithChange(ordered, otherSignatures, side == ReadingChangeIds.Retired, form.EntryMerges);
            for (var i = 0; i < ordered.Length; i++)
                result.TryAdd(ReadingChangeIds.Of(form.Word, side, ordered[i]), ReadingMechanisms.ForAlert(classes[i].Mechanism, ordered[i], otherSignatures));
        }
        foreach (var (before, after, _) in form.SenseChanges ?? [])
            result.TryAdd(ReadingChangeIds.OfSense(form.Word, before, after), ReadingMechanisms.SenseChange);
        return result;
    }

    private static IEnumerable<Change> Changes(ReadingDeltaForm form)
    {
        foreach (var (signature, _) in form.Retired)
            yield return new(ReadingChangeIds.Of(form.Word, ReadingChangeIds.Retired, signature),
                ReadingChangeIds.GroupOf(ReadingChangeIds.Retired, signature), ReadingChangeIds.Retired, signature, null);
        foreach (var (signature, _) in form.Added)
            yield return new(ReadingChangeIds.Of(form.Word, ReadingChangeIds.Added, signature),
                ReadingChangeIds.GroupOf(ReadingChangeIds.Added, signature), ReadingChangeIds.Added, signature, null);
        foreach (var (before, after, _) in form.SenseChanges ?? [])
            yield return new(ReadingChangeIds.OfSense(form.Word, before, after), ReadingChangeIds.GroupOfSense(before, after),
                ReadingChangeIds.Sense, before, after);
    }

    private static string? Kind(ReadingDeltaForm form, Change change, WordOpinions word, bool misspelled)
    {
        var approved = word.HumanApproved;
        var personJudged = approved.Concat(word.HumanDisapproved)
            .Any(item => ReadingSignature.ApprovalKept(item, change.Signature));
        if (change.Side != ReadingChangeIds.Added)
        {
            if (approved.Any(item => Lost(item, change, form))) return ReadingAlertKinds.ApprovedLost;
            if (!personJudged && word.AssistantApproved.Any(item => Lost(item, change, form))) return ReadingAlertKinds.AssistantApprovedChanged;
            if (!approved.IsDefaultOrEmpty) return ReadingAlertKinds.ApprovedChanged;
            // A sense-only change is a lexicon edit, not a parser change, so it raises no Alert.
            if (change.Side == ReadingChangeIds.Sense || form.Classes.Contains(ReadingDeltaClasses.Rejected)) return null;
            return form.Classes.Contains(ReadingDeltaClasses.Lost) ? ReadingAlertKinds.Lost : ReadingAlertKinds.Changed;
        }
        if (misspelled) return ReadingAlertKinds.MisspelledGained;
        if (word.HumanDisapproved.Any(item => ReadingSignature.ApprovalKept(item, change.Signature))) return ReadingAlertKinds.DisapprovedGained;
        if (!personJudged && word.AssistantDisapproved.Any(item => ReadingSignature.ApprovalKept(item, change.Signature)))
            return ReadingAlertKinds.AssistantDisapprovedGained;
        var replacing = form.Retired.Count > 0 || form.SenseChanges is { Count: > 0 };
        if (!approved.IsDefaultOrEmpty)
        {
            if (approved.Any(item => ReadingSignature.ApprovalKept(item, change.Signature))) return null;
            return replacing ? ReadingAlertKinds.ApprovedChanged : form.BeforeCount > 0 ? ReadingAlertKinds.UnexpectedHomograph : ReadingAlertKinds.ApprovedChanged;
        }
        if (form.Classes.Contains(ReadingDeltaClasses.Doubled) && form.Pattern is not { Accepts: true }) return ReadingAlertKinds.NewlyDoubled;
        return replacing && form.BeforeCount > 0 ? ReadingAlertKinds.Changed : null;
    }

    // An approval speaks only for its own Reading, so every Reading the word now has needs one.
    private static bool EveryReadingApproved(ReadingDeltaForm form, WordOpinions word) =>
        form.AfterReadings.Any() && form.AfterReadings.All(reading =>
            word.HumanApproved.Any(approval => ReadingSignature.ApprovalKept(approval, reading)) ||
            word.AssistantApproved.Any(approval => ReadingSignature.ApprovalKept(approval, reading)) &&
            !word.HumanDisapproved.Any(rejected => ReadingSignature.ApprovalKept(rejected, reading)));

    // An approval the change's Reading kept before the Trial and no Reading keeps after it.
    private static bool Lost(ReadingSignature approval, Change change, ReadingDeltaForm form) =>
        ReadingSignature.ApprovalKept(approval, change.Signature) &&
        !form.AfterReadings.Any(reading => ReadingSignature.ApprovalKept(approval, reading));
}
