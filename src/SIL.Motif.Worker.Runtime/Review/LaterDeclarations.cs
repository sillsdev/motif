using System.Text;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// Combines what was declared on a finished Trial: a later list of one kind replaces the earlier list of that kind, and a
/// kind not given again is kept. Nothing the Trial was queued with is replaced or recorded again.
/// </summary>
internal static class LaterDeclarations
{
    /// <summary>Words are the same when their decomposed forms are; case still tells them apart.</summary>
    internal static readonly IEqualityComparer<string> SameWord = EqualityComparer<string>.Create(
        (left, right) => string.Equals(left is null ? null : Key(left), right is null ? null : Key(right), StringComparison.Ordinal),
        word => Key(word).GetHashCode(StringComparison.Ordinal));

    private static string Key(string word) => WordTypeKey.Of(word.Trim());

    private static string Word(string line) => Key(line.Split('\t', 2)[0]);

    /// <summary>The lines of one kind, in the order they were declared.</summary>
    internal static IReadOnlyList<string> Lines(IReadOnlyList<TrialLaterDeclaration> declarations, string kind) =>
        declarations.Where(item => item.Kind == kind).SelectMany(item => item.Lines).ToArray();

    /// <summary>The distinct words of declaration lines, blank lines skipped.</summary>
    internal static IReadOnlyList<string> Words(IEnumerable<string>? lines) =>
        (lines ?? []).Select(Word).Where(word => word.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    internal static IReadOnlyList<TrialLaterDeclaration> Combine(IReadOnlyList<TrialLaterDeclaration> earlier,
        TrialJobInput queued, ReviewPublishRequest request, IEnumerable<string> measuredWords)
    {
        var measured = measuredWords.Select(Key).ToHashSet(StringComparer.Ordinal);
        var result = earlier.ToList();
        var now = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        // A null list leaves the kind as it was; an empty one withdraws it.
        void Declare(string kind, IEnumerable<string>? lines, IEnumerable<string>? queuedLines)
        {
            if (lines is null) return;
            var startWords = Words(queuedLines).ToHashSet(StringComparer.Ordinal);
            var given = lines.Where(line => line.Trim().Length > 0 && !startWords.Contains(Word(line)))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (Lines(result, kind).SequenceEqual(given, StringComparer.Ordinal)) return;
            result.RemoveAll(item => item.Kind == kind);
            if (given.Length == 0) return;
            var by = request.DeclaredBy ?? throw new InvalidOperationException("A declaration needs the identity that makes it.");
            result.Add(new TrialLaterDeclaration(kind, by, now, given,
                Words(given).Where(word => !measured.Contains(word)).Order(StringComparer.Ordinal).ToArray()));
        }

        var (gold, goldError) = CompetingParse.ParseWaivers(request.ExpectedGoldDoubled);
        if (goldError is not null) throw new TrialGoldDoubledWaiversUnreadableException(goldError);
        Declare(TrialDeclarationKinds.Loss, request.ExpectedLosses is null ? null
            : AfterTrialLossDeclaration.Parse(request.ExpectedLosses).Select(item => item.Line),
            AfterTrialLossDeclaration.AtStart(queued.ExpectedLosses).Words);
        Declare(TrialDeclarationKinds.GoldDoubled, request.ExpectedGoldDoubled is null ? null
            : gold.Select(item => item.Word + "\t" + item.Reason), queued.ExpectedGoldDoubled);
        var (open, openError) = CompetingParse.ParseWaivers(request.ExpectedOpen, "--expect-open");
        if (openError is not null) throw new TrialGoldDoubledWaiversUnreadableException(openError);
        Declare(TrialDeclarationKinds.Open, request.ExpectedOpen is null ? null
            : open.Select(item => item.Word + "\t" + item.Reason), queued.ExpectedOpen);
        Declare(TrialDeclarationKinds.ExpectedCapped, request.ExpectedCapped is null ? null
            : Words(request.ExpectedCapped), queued.ExpectedCapped);
        var (causes, causeError) = LostReadingCauses.Parse(request.ExpectedLostReadings);
        if (causeError is not null) throw new TrialGoldDoubledWaiversUnreadableException(causeError);
        if (request.ExpectedLostReadings is not null)
        {
            var lines = causes.Select(item => item.What + "\t" + item.Reason).Except(queued.ExpectedLostReadings ?? [], StringComparer.Ordinal)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (!Lines(result, TrialDeclarationKinds.LostReading).SequenceEqual(lines, StringComparer.Ordinal))
            {
                result.RemoveAll(item => item.Kind == TrialDeclarationKinds.LostReading);
                // A line that matches nothing is named by the report itself.
                if (lines.Length > 0)
                    result.Add(new TrialLaterDeclaration(TrialDeclarationKinds.LostReading,
                        request.DeclaredBy ?? throw new InvalidOperationException("A declaration needs the identity that makes it."),
                        now, lines, []));
            }
        }
        // A reason names no word, so it is kept as written and nothing of it can be left unmeasured.
        if (request.ExpectedWork?.Trim() is { Length: > 0 } reason && queued.ExpectedWork is null &&
            !Lines(result, TrialDeclarationKinds.ExpectedWork).SequenceEqual([reason], StringComparer.Ordinal))
        {
            result.RemoveAll(item => item.Kind == TrialDeclarationKinds.ExpectedWork);
            result.Add(new TrialLaterDeclaration(TrialDeclarationKinds.ExpectedWork,
                request.DeclaredBy ?? throw new InvalidOperationException("A declaration needs the identity that makes it."),
                now, [reason], []));
        }
        if (request.ExpectedSplitListed?.Trim() is { Length: > 0 } splitReason && queued.ExpectedSplitListed is null &&
            !Lines(result, TrialDeclarationKinds.ExpectedSplitListed).SequenceEqual([splitReason], StringComparer.Ordinal))
        {
            result.RemoveAll(item => item.Kind == TrialDeclarationKinds.ExpectedSplitListed);
            result.Add(new TrialLaterDeclaration(TrialDeclarationKinds.ExpectedSplitListed,
                request.DeclaredBy ?? throw new InvalidOperationException("A declaration needs the identity that makes it."),
                now, [splitReason], []));
        }
        return result;
    }
}
