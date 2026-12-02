using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// A Proposal's own lists for the Regression Selection: the words it adds, sets aside and removes, each with a reason, and
/// the words it only measures. Listing changes nothing in the Regression Selection; Apply carries the lists out through the
/// same repository methods a direct edit uses, so the word limit is judged in one place.
/// </summary>
public static class ProposalRegressionCommands
{
    /// <summary>Lists words on, or drops words from, an open Proposal.</summary>
    public static CommandOutcome<ProposalRegressionResponse> Edit(ProposalRegressionRequest request,
        RegressionCaller caller = RegressionCaller.Lane)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lists = new (string Action, IReadOnlyList<string>? Given)[]
        {
            (ProposalRegressionActions.Add, request.Add), (ProposalRegressionActions.SetAside, request.SetAside),
            (ProposalRegressionActions.Remove, request.Remove), (ProposalRegressionActions.Measure, request.Measure),
        };
        var normalized = new List<(string Action, List<string> Words)>();
        foreach (var (action, given) in lists)
        {
            if (given is null || given.Count == 0) continue;
            if (RegressionSelectionCommands.WordsProblem(given, out var words) is { } problem) return Invalid(problem);
            normalized.Add((action, words));
        }
        var dropped = new List<string>();
        if (request.Drop is { Count: > 0 } && RegressionSelectionCommands.WordsProblem(request.Drop, out dropped) is { } dropProblem)
            return Invalid(dropProblem);
        if (normalized.Count == 0 && dropped.Count == 0)
            return Invalid("Name words to add, set aside, remove or measure, or words to drop.");
        var everything = normalized.SelectMany(item => item.Words).Concat(dropped).ToList();
        if (everything.Count != everything.Distinct(StringComparer.Ordinal).Count())
            return Invalid("A word can be on only one list in one call, and cannot be listed and dropped together.");
        var reason = request.Reason?.Trim();
        var needsReason = normalized.Any(item => item.Action != ProposalRegressionActions.Measure);
        if (needsReason)
        {
            var verb = normalized.First(item => item.Action != ProposalRegressionActions.Measure).Action;
            if (RegressionSelectionCommands.ReasonProblem(reason, verb == ProposalRegressionActions.SetAside ? "set aside" : verb) is { } why)
                return Invalid(why);
        }
        else if (!string.IsNullOrEmpty(reason))
            return Invalid("A reason goes with the words added, set aside or removed; words only measured or dropped take none.");
        if (RegressionSelectionCommands.ByProblem(request.By) is { } byProblem) return Invalid(byProblem);
        var by = string.IsNullOrWhiteSpace(request.By) ? Environment.UserName : request.By.Trim();
        var utc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            string id;
            try
            {
                id = ProposalCommands.NormalizeId(request.ProposalId);
                var record = new ProposalRepository(database).Get(CanonicalId.Parse(id));
                if (ProposalLifecycle.IsTerminal(record.Status))
                    return CommandOutcome<ProposalRegressionResponse>.Refused(new Refusal(RefusalCodes.ProposalInvalidStatus,
                        FailureReason.Refused,
                        $"Proposal {id} is '{record.Status}', so its Regression Selection words can no longer change. Open a Proposal to carry them instead.",
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["proposalId"] = id, ["status"] = record.Status }));
            }
            catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException)
            {
                return CommandOutcome<ProposalRegressionResponse>.Refused(ProposalCommands.ProposalNotFound(request.ProposalId));
            }
            var repository = new ProposalRegressionWordsRepository(database);
            var carried = repository.Edit(id, normalized.Select(item => (item.Action, (IReadOnlyList<string>)item.Words)).ToArray(),
                reason, by, utc, dropped);
            if (carried.Count > 0)
                return CommandOutcome<ProposalRegressionResponse>.Refused(new Refusal(RefusalCodes.SelectionRegressionWordState, FailureReason.Refused,
                    $"Nothing was changed for {string.Join(", ", carried.Select(word => "'" + word + "'"))}: Apply has already carried the word out or the word is not on the Proposal.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["words"] = string.Join(' ', carried) }));
            return CommandOutcome<ProposalRegressionResponse>.Success(new ProposalRegressionResponse(id,
                normalized.SelectMany(item => item.Words).ToArray(), dropped, ViewOf(repository.Get(id))));
        });
    }

    /// <summary>
    /// The words a Trial of the Proposal measures beyond its own list and the Regression Selection: the Proposal's added and
    /// measured words not yet carried out. A Trial measures them; it never puts them in the Regression Selection.
    /// </summary>
    internal static IReadOnlyList<string> WorkingSet(string fwDataPath, string productVersion, string proposalId)
    {
        string id;
        try { id = ProposalCommands.NormalizeId(proposalId); }
        catch (ArgumentException) { return []; }
        var read = ProjectStoreCommand.Run(fwDataPath, productVersion, (database, _) =>
            CommandOutcome<IReadOnlyList<string>>.Success(new ProposalRegressionWordsRepository(database).WorkingSet(id)));
        return read.Succeeded ? read.Value! : [];
    }

    /// <summary>The Proposal's lists as a view; null when it lists nothing.</summary>
    public static ProposalRegressionView? Read(MotifDatabase database, string proposalId)
    {
        var words = new ProposalRegressionWordsRepository(database).Get(proposalId);
        return words.Count == 0 ? null : ViewOf(words);
    }

    internal static ProposalRegressionView ViewOf(IReadOnlyList<ProposalRegressionWord> words)
    {
        IReadOnlyList<ProposalRegressionWordView> Of(string action) => words.Where(word => word.Action == action)
            .Select(word => new ProposalRegressionWordView(word.Word, word.Reason, word.ListedBy, word.ListedUtc, word.AppliedUtc)).ToArray();
        return new ProposalRegressionView(Of(ProposalRegressionActions.Add), Of(ProposalRegressionActions.SetAside),
            Of(ProposalRegressionActions.Remove), Of(ProposalRegressionActions.Measure),
            words.Where(word => word.AppliedUtc is null && word.Action is ProposalRegressionActions.Add or ProposalRegressionActions.Measure)
                .Select(word => word.Word).ToArray());
    }

    /// <summary>
    /// Judges what Apply would do to the Regression Selection for this Proposal without writing it. Null when Apply can go
    /// ahead; otherwise the refusal, which is the Regression Selection's own (the word limit with its options, or a word
    /// missing or in the wrong state).
    /// </summary>
    public static Refusal? Check(MotifDatabase database, string proposalId, int? raiseLimit, IReadOnlyList<string>? setAside)
    {
        var (changes, plan, adds) = Plan(database, proposalId, raiseLimit, setAside, out var invalid);
        if (invalid is not null) return invalid;
        if (changes.Count == 0) return null;
        var repository = new RegressionSelectionRepository(database);
        var result = repository.ApplyProposalWords(proposalId, changes, Now(), plan, dryRun: true);
        return RegressionSelectionCommands.RefusalFor("add", adds, result, repository.MeasuredCost);
    }

    /// <summary>
    /// Carries the Proposal's pending lists out on the Regression Selection and stamps them applied; safe to repeat, since only
    /// pending words are read. Returns a note naming the refusal code and the words not carried, or null when it went through
    /// or nothing was pending.
    /// </summary>
    public static string? Carry(MotifDatabase database, string proposalId, int? raiseLimit, IReadOnlyList<string>? setAside)
    {
        var (changes, plan, adds) = Plan(database, proposalId, raiseLimit, setAside, out var invalid);
        if (invalid is not null) return invalid.Message;
        var utc = Now();
        if (changes.Count > 0)
        {
            var repository = new RegressionSelectionRepository(database);
            var result = repository.ApplyProposalWords(proposalId, changes, utc, plan);
            if (RegressionSelectionCommands.RefusalFor("add", adds, result, repository.MeasuredCost) is { } refusal)
                return $"{refusal.Code}: {refusal.Message} Not carried: {string.Join(", ", changes.Select(change => change.Operation + " " + change.Word))}.";
        }
        new ProposalRegressionWordsRepository(database).MarkApplied(proposalId, utc);
        return null;
    }

    private static (List<ProposalWordChange> Changes, RegressionLimitPlan? Plan, int Adds) Plan(MotifDatabase database,
        string proposalId, int? raiseLimit, IReadOnlyList<string>? setAside, out Refusal? invalid)
    {
        invalid = null;
        var changes = new ProposalRegressionWordsRepository(database).Pending(proposalId)
            .Where(word => word.Action != ProposalRegressionActions.Measure)
            .Select(word => new ProposalWordChange(word.Word, word.Action, word.Reason!)).ToList();
        var named = new List<string>();
        foreach (var raw in setAside ?? [])
        {
            var form = (raw ?? "").Trim().Normalize(NormalizationForm.FormD);
            if (form.Length == 0)
            {
                invalid = new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument, "A word to set aside cannot be empty.");
                break;
            }
            if (!named.Contains(form, StringComparer.Ordinal)) named.Add(form);
        }
        if (raiseLimit <= 0)
            invalid = new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument, "The word limit must be above zero.");
        var plan = raiseLimit is null && named.Count == 0 ? null : new RegressionLimitPlan(raiseLimit, named);
        return (changes, plan, changes.Count(change => change.Operation == ProposalRegressionActions.Add));
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private static CommandOutcome<ProposalRegressionResponse> Invalid(string message) =>
        CommandOutcome<ProposalRegressionResponse>.Refused(new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument, message));
}
