using System.Globalization;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Workset;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Measures a hypothesis's predicted forms against letter-swap non-words made from them, over the words of the saved project.
/// The counts become the test result, so a hypothesis test needs no hand-filled control file for them.
/// </summary>
internal static class HypothesisNonWordsMeasure
{
    internal const string LetterSwap = "letter-swap";
    internal const int DefaultCount = 100;
    internal const int MaximumCount = 1000;

    /// <summary>A test result filled from the counts, and the rates behind it.</summary>
    internal sealed record Measured(HypothesisTestResult Result, HypothesisNonWords NonWords);

    internal static CommandOutcome<Measured> Run(RecordHypothesisTestRequest request, HypothesisRecord hypothesis)
    {
        if (!TryParse(request.NonWords!, out var count))
            return Invalid($"--non-words is {LetterSwap} or {LetterSwap}:N with N from 1 to {MaximumCount}.");
        var given = request.Result;
        if (given.Query is not null || given.Saved is not null || given.Verdict is not null || given.Predicted != 0 ||
            given.RuleHits != 0 || given.Controls is { Count: > 0 } || given.Margin is not null)
            return Invalid("--non-words fills the verdict, the predicted forms, the rule hits, the controls and the margin itself; " +
                "the file may carry only the Trial numbers and a command.");
        var located = ProjectStoreCommand.LocateProject(request.FwDataPath);
        if (!located.Succeeded) return CommandOutcome<Measured>.Refused(located.Refusal!);
        var seed = WorksetPlanner.DefaultSeed(hypothesis.HypothesisId);
        try
        {
            return ProjectStoreCommand.RunOperation(request.FwDataPath, () => ProjectReadCache.ReadSaved(located.Value!, (_, cache) =>
            {
                var fold = QueryFold.Compile(QueryFold.ResolveProject(QueryFold.Default, FormsQueryCommand.ProjectFold(located.Value!)));
                var corpus = GroupQueryCommand.ReadCorpus(cache, out var notes);
                var attested = corpus.Select(word => fold(word.Form)).Where(key => key.Length > 0).ToHashSet(StringComparer.Ordinal);
                var made = LetterSwaps.Make(hypothesis.ChangeText, hypothesis.Predictions, corpus, fold, attested.Contains, count, seed,
                    FormSegmentation.Classes(cache));
                if (made.Swaps.Count == 0)
                    return Invalid($"The change '{hypothesis.ChangeText}' of {hypothesis.HypothesisId} names no gained letters, no other " +
                        "letter of its class was found, or no predicted form holds the gained letters, so there are no non-words to make.");
                var realHits = made.Swaps.Count(swap => attested.Contains(fold(swap.Base)));
                var nonWordHits = made.Swaps.Count(swap => swap.Attested);
                var forms = made.Swaps.Count;
                var verdict = FormQuery.ControlVerdict(realHits, [nonWordHits]);
                if (verdict == HypothesisVerdicts.Pass && given.TrialAttestedLosses is null)
                {
                    verdict = HypothesisVerdicts.Undecided;
                    notes.Add("The counts would pass, but a PASS needs trial_attested_losses; run the Trial and give it in the file.");
                }
                if (forms < count)
                    notes.Add($"{forms} predicted forms hold the gained letters, so {forms} non-words were made, fewer than the {count} asked for.");
                var report = new HypothesisNonWords(LetterSwap, count, forms, realHits, Rate(realHits, forms), nonWordHits,
                    Rate(nonWordHits, forms), made.Letters, seed, notes);
                var result = given with
                {
                    Verdict = verdict, Predicted = forms, RuleHits = realHits,
                    Controls = new Dictionary<string, int>(StringComparer.Ordinal) { [LetterSwap] = nonWordHits },
                };
                return CommandOutcome<Measured>.Success(new Measured(result, report));
            }));
        }
        catch (QueryRefusalException refused)
        {
            return CommandOutcome<Measured>.Refused(refused.Refusal);
        }
    }

    private static double Rate(int hits, int forms) => forms == 0 ? 0 : Math.Round((double)hits / forms, 4);

    private static bool TryParse(string spec, out int count)
    {
        count = DefaultCount;
        var parts = spec.Trim().Split(':', 2);
        if (!string.Equals(parts[0], LetterSwap, StringComparison.Ordinal)) return false;
        return parts.Length == 1 ||
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out count) && count is >= 1 and <= MaximumCount;
    }

    private static CommandOutcome<Measured> Invalid(string message) =>
        CommandOutcome<Measured>.Refused(new Refusal(RefusalCodes.HypothesisInvalid, FailureReason.InvalidArgument, message));
}
