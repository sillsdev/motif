using System.Text;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Counts, before a Trial parses its change, the words meant to parse that the Baseline reads no way.</summary>
internal static class TrialOpenWords
{
    /// <summary>The notice to show, or null when every such word has a reading or is declared open.</summary>
    internal static string? Notice(EnqueueTrialRequest request,
        IReadOnlyList<(IReadOnlyList<string> CaseKeys, IReadOnlyList<string> AssessmentIds)> measured)
    {
        if (request.ReviewSnapshot is not { } snapshot) return null;
        var read = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
            CommandOutcome<string>.Success(Count(new AssessmentRepository(database), snapshot, request, measured)
                .ToString(System.Globalization.CultureInfo.InvariantCulture)));
        // A notice never stops a Trial.
        if (!read.Succeeded || int.Parse(read.Value!, System.Globalization.CultureInfo.InvariantCulture) is not (> 0 and var count))
            return null;
        return $"{count:N0} approved or gold {(count == 1 ? "word has" : "words have")} no reading in the Baseline and " +
            $"{(count == 1 ? "is" : "are")} not in --expect-open (MCP: expect_open); the Trial holds on any that still " +
            "have none. When it ends, write them with `motif proposal trial --project \"" + request.FwDataPath +
            "\" " + request.ProposalId + " --out open.tsv --select open`, then give that file to --expect-open.";
    }

    private static int Count(AssessmentRepository repository, FrozenReviewInputs snapshot,
        EnqueueTrialRequest request,
        IReadOnlyList<(IReadOnlyList<string> CaseKeys, IReadOnlyList<string> AssessmentIds)> measured)
    {
        static string Key(string word) => word.Normalize(NormalizationForm.FormC);
        var declared = (request.ExpectedOpen ?? []).Select(line => Key(line.Split('\t')[0].Trim()))
            .ToHashSet(StringComparer.Ordinal);
        var cases = snapshot.Cases.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (caseKeys, assessmentIds) in measured)
        {
            var finished = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var assessmentId in assessmentIds)
                foreach (var (word, hasReading) in repository.ReadCompletedWordStates(assessmentId))
                    finished[word] = finished.GetValueOrDefault(word) || hasReading;
            foreach (var caseKey in caseKeys)
            {
                if (!cases.TryGetValue(caseKey, out var item) ||
                    !finished.TryGetValue(item.Word, out var hasReading) || hasReading ||
                    !WordTrialVerdict.MeantToParse(item.Memberships, item.Assertions))
                    continue;
                // A sentence-initial spelling reads when its lowercase form does; an unfinished or absent twin does not hide it.
                if (request.ReviewBeforeExpansions?.TryGetValue(caseKey, out var form) == true &&
                    finished.TryGetValue(form, out var twinHasReading) && twinHasReading)
                    continue;
                if (!declared.Contains(Key(item.Word))) open.Add(Key(item.Word));
            }
        }
        return open.Count;
    }
}
