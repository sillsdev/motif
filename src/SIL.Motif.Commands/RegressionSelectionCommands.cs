using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Who an edit of the Regression Selection is recorded as made by.</summary>
public enum RegressionCaller
{
    /// <summary>A lane or agent; the default, because a caller that cannot show it is a person must not be recorded as one.</summary>
    Lane,

    /// <summary>A person at the command line who did not declare an autonomous run.</summary>
    Person,
}

/// <summary>
/// Edits the project's Regression Selection directly: add, set aside, restore and remove. Each edit is one transaction, so a
/// word list with one refused word changes nothing. It records who, when and why. An add or restore that would take the
/// Active words past the project's word limit is refused with the count, the limit and ranked suggestions, unless it raises
/// the limit or names Active words to set aside; both are recorded. It is never run by a Trial, Assessment or Apply on its
/// own. Direct edits touch only Motif's own store, never the FieldWorks project (ADR 0011).
/// </summary>
public static class RegressionSelectionCommands
{
    /// <summary>The longest word form, in characters of its NFD form.</summary>
    public const int MaxWordLength = 256;

    /// <summary>The longest reason, in characters.</summary>
    public const int MaxReasonLength = 2000;

    /// <summary>The longest name a caller may give for itself, in characters.</summary>
    public const int MaxByLength = 256;

    private const int Named = 10;

    /// <summary>Adds words as Active, creating the Regression Selection on first use. A word already stored is reported and left alone.</summary>
    public static CommandOutcome<RegressionEditResponse> Add(AddRegressionWordsRequest request,
        RegressionCaller caller = RegressionCaller.Lane)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request.Words, request.Reason, "add", out var words, out var reason) is { } problem) return problem;
        var audit = Audit("add", request.By, caller, reason);
        if (CheckBy(request.By) is { } badBy) return badBy;
        if (CheckLimitPlan(request.RaiseLimit, request.SetAside, out var plan) is { } badPlan) return badPlan;
        return Run(request.ProjectPath, words, audit, repository => repository.AddWords(words, audit, plan));
    }

    /// <summary>Sets Active words aside as Dormant, keeping each word's record, with the date and the reason.</summary>
    public static CommandOutcome<RegressionEditResponse> SetAside(SetAsideRegressionWordsRequest request,
        RegressionCaller caller = RegressionCaller.Lane)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request.Words, request.Reason, "set aside", out var words, out var reason) is { } problem) return problem;
        var audit = Audit("set-aside", request.By, caller, reason);
        if (CheckBy(request.By) is { } badBy) return badBy;
        return Run(request.ProjectPath, words, audit, repository => repository.SetAsideWords(words, audit));
    }

    /// <summary>Returns Dormant words to Active.</summary>
    public static CommandOutcome<RegressionEditResponse> Restore(RestoreRegressionWordsRequest request,
        RegressionCaller caller = RegressionCaller.Lane)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request.Words, null, "restore", out var words, out _) is { } problem) return problem;
        var audit = Audit("restore", request.By, caller, null);
        if (CheckBy(request.By) is { } badBy) return badBy;
        if (CheckLimitPlan(request.RaiseLimit, request.SetAside, out var plan) is { } badPlan) return badPlan;
        return Run(request.ProjectPath, words, audit, repository => repository.RestoreWords(words, audit, plan));
    }

    /// <summary>Deletes words for good, in either state; the reason stays in the edit history after the word is gone.</summary>
    public static CommandOutcome<RegressionEditResponse> Remove(RemoveRegressionWordsRequest request,
        RegressionCaller caller = RegressionCaller.Lane)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Check(request.Words, request.Reason, "remove", out var words, out var reason) is { } problem) return problem;
        var audit = Audit("remove", request.By, caller, reason);
        if (CheckBy(request.By) is { } badBy) return badBy;
        return Run(request.ProjectPath, words, audit, repository => repository.RemoveWords(words, audit));
    }

    private static CommandOutcome<RegressionEditResponse> Run(string projectPath, List<string> words, RegressionAudit audit,
        Func<RegressionSelectionRepository, RegressionEditResult> edit)
    {
        var action = audit.Operation;
        return ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new RegressionSelectionRepository(database);
            var result = edit(repository);
            if (RefusalFor(action, words.Count, result, repository.MeasuredCost) is { } refusal)
                return CommandOutcome<RegressionEditResponse>.Refused(refusal);
            ProjectDiagnosticLog.AppendLine(projectPath, LogLine(audit, words, result));
            return CommandOutcome<RegressionEditResponse>.Success(new RegressionEditResponse(action, result.Changed,
                result.Unchanged, audit.Reason, audit.By, audit.Kind, audit.Utc, result.Created, result.ActiveCount, result.DormantCount, result.Limit,
                result.Limit - result.ActiveCount, result.SetAside ?? [], result.LimitRaisedFrom,
                CostOf(repository.MeasuredCost(), result.ActiveCount)));
        });
    }

    /// <summary>
    /// Shows the word limit with the Active count and the measured parse cost, or with <see cref="RegressionLimitRequest.Set"/>
    /// sets it, creating the Regression Selection when the project has none. A limit below the Active count is allowed.
    /// </summary>
    public static CommandOutcome<RegressionLimitResponse> Limit(RegressionLimitRequest request,
        RegressionCaller caller = RegressionCaller.Lane)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Set is null)
        {
            if (!string.IsNullOrWhiteSpace(request.Reason))
                return InvalidLimit("A reason goes with --set; without it the limit is only shown.");
            var none = new RegressionLimitResponse(false, RegressionSelectionRepository.DefaultLimit, 0, 0,
                RegressionSelectionRepository.DefaultLimit, CostOf(new RegressionMeasuredCost(0, 0, null), 0), null, []);
            return ProjectStoreCommand.ReadExisting(request.ProjectPath, CommandOutcome<RegressionLimitResponse>.Success(none),
                (database, _) => CommandOutcome<RegressionLimitResponse>.Success(LimitState(new RegressionSelectionRepository(database), null)));
        }
        if (request.Set <= 0) return InvalidLimit("The word limit must be above zero.");
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason)) return InvalidLimit("Say why: a reason is required to set the word limit.");
        if (reason.Any(char.IsControl)) return InvalidLimit("The reason is one line: no newlines or other control characters.");
        if (reason.Length > MaxReasonLength) return InvalidLimit($"The reason can be at most {MaxReasonLength} characters.");
        if (CheckBy(request.By) is { } badBy) return CommandOutcome<RegressionLimitResponse>.Refused(badBy.Refusal!);
        var audit = Audit("set-limit", request.By, caller, reason);
        return ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new RegressionSelectionRepository(database);
            var previous = repository.SetLimitRecorded(request.Set.Value, audit);
            ProjectDiagnosticLog.AppendLine(request.ProjectPath,
                $"Regression Selection word limit set to {request.Set.Value.ToString(CultureInfo.InvariantCulture)} by {audit.By} ({audit.Kind}); reason: {reason}.");
            return CommandOutcome<RegressionLimitResponse>.Success(LimitState(repository, previous));
        });
    }

    private static RegressionLimitResponse LimitState(RegressionSelectionRepository repository, int? previous)
    {
        var stored = repository.Get();
        if (stored is null)
            return new RegressionLimitResponse(false, RegressionSelectionRepository.DefaultLimit, 0, 0,
                RegressionSelectionRepository.DefaultLimit, CostOf(new RegressionMeasuredCost(0, 0, null), 0), previous, []);
        var active = stored.Words.Count(word => word.State == "Active");
        return new RegressionLimitResponse(true, stored.Limit, active, stored.Words.Count - active, stored.Limit - active,
            CostOf(repository.MeasuredCost(), active), previous,
            repository.LimitHistory().Select(row => new RegressionLimitChangeProjection(row.Utc, row.EditedBy, row.Kind, row.OldLimit,
                row.NewLimit, row.Reason)).ToArray());
    }

    private static RegressionCostProjection CostOf(RegressionMeasuredCost measured, int words) =>
        new(words, measured.Measured, measured.MeanMilliseconds, measured.MeanMilliseconds is { } mean ? mean * words / 1000.0 : null);

    private static CommandOutcome<RegressionLimitResponse> InvalidLimit(string message) =>
        CommandOutcome<RegressionLimitResponse>.Refused(new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<RegressionEditResponse>? CheckLimitPlan(int? raise, IReadOnlyList<string>? setAside, out RegressionLimitPlan? plan)
    {
        plan = null;
        if (raise is null && (setAside is null || setAside.Count == 0)) return null;
        if (raise <= 0) return Invalid("The word limit must be above zero.");
        var named = new List<string>();
        foreach (var raw in setAside ?? [])
        {
            var form = (raw ?? "").Trim().Normalize(NormalizationForm.FormD);
            if (form.Length == 0) return Invalid("A word to set aside cannot be empty.");
            if (!named.Contains(form, StringComparer.Ordinal)) named.Add(form);
        }
        plan = new RegressionLimitPlan(raise, named);
        return null;
    }

    /// <summary>
    /// The refusal a refused edit carries, or null when the edit was not refused: the word limit with its count, options and
    /// ranked suggestions; a limit raise that is no raise; a word the Selection lacks; or a word in the wrong state.
    /// </summary>
    internal static Refusal? RefusalFor(string action, int wordCount, RegressionEditResult result, Func<RegressionMeasuredCost> measured)
    {
        if (result.OverLimit is { } over) return OverLimitRefusal(action, wordCount, over, measured());
        if (result.NotARaise is { } current)
            return new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument,
                $"The word limit is {current.ToString("N0", CultureInfo.InvariantCulture)} already; --raise-limit must be above it.");
        if (result.Missing.Count > 0)
            return WordsRefusal(RefusalCodes.SelectionRegressionWordNotFound, FailureReason.NotFound,
                $"Nothing was changed. {Quoted(result.Missing)} {(result.Missing.Count == 1 ? "is" : "are")} not in the Regression Selection.",
                result.Missing);
        if (result.WrongState.Count > 0)
        {
            var (state, advice) = action == "restore"
                ? ("Active", "Restore takes Dormant words only.")
                : ("Dormant", "Set aside takes Active words only; restore it first if it should come back.");
            return WordsRefusal(RefusalCodes.SelectionRegressionWordState, FailureReason.Refused,
                $"Nothing was changed. {Quoted(result.WrongState)} {(result.WrongState.Count == 1 ? "is" : "are")} already {state}. {advice}",
                result.WrongState);
        }
        return null;
    }

    private static Refusal WordsRefusal(string code, FailureReason reason, string message, IReadOnlyList<string> words) =>
        new(code, reason, message, new Dictionary<string, string>(StringComparer.Ordinal) { ["words"] = string.Join(' ', words) });

    private static Refusal OverLimitRefusal(string action, int wordCount, RegressionOverLimit over,
        RegressionMeasuredCost measured)
    {
        var shown = over.Suggestions.Take(Math.Min(Math.Max(over.Over, Named), 50)).ToArray();
        var verb = action == "restore" ? "Restoring" : "Adding";
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"Nothing was changed. {verb} {wordCount:N0} {(wordCount == 1 ? "word" : "words")} would leave {over.Needed:N0} Active words against a limit of {over.Limit:N0} ({over.Over:N0} over). ");
        text.Append(CultureInfo.InvariantCulture,
            $"Raise the limit to at least {over.Needed:N0} with --raise-limit, or name at least {over.Over:N0} Active {(over.Over == 1 ? "word" : "words")} to set aside with --set-aside. ");
        if (shown.Length > 0)
            text.Append("Suggested to set aside, most suitable first; none is set aside unless you name it, and redundancy is judged one word at a time, so setting several aside together can leave a grammar object unused: ")
                .Append(string.Join("; ", shown.Select(Describe))).Append('.');
        if (measured.MeanMilliseconds is { } mean)
            text.Append(CultureInfo.InvariantCulture,
                $" At {over.Needed:N0} words a Trial's regression parse is about {mean * over.Needed / 1000.0:N1} s, from {measured.Measured:N0} timed words at a mean of {mean:N1} ms.");
        return new Refusal(RefusalCodes.SelectionRegressionOverLimit, FailureReason.Refused,
            text.ToString(), new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["limit"] = over.Limit.ToString(CultureInfo.InvariantCulture),
                ["needed"] = over.Needed.ToString(CultureInfo.InvariantCulture),
                ["over"] = over.Over.ToString(CultureInfo.InvariantCulture),
                ["suggested"] = string.Join(' ', shown.Select(suggestion => suggestion.Word)),
            });
    }

    private static string Describe(RegressionSuggestion suggestion) =>
        suggestion.Redundant
            ? $"{suggestion.Word} (redundant: every grammar object its analyses use is also used by another Active word)"
            : suggestion.ResultChangedUtc is { } utc
                ? $"{suggestion.Word} (result unchanged since {utc})"
                : $"{suggestion.Word} (no Baseline parse has measured it)";

    private static string LogLine(RegressionAudit audit, List<string> words, RegressionEditResult result) =>
        $"Regression Selection {audit.Operation} by {audit.By} ({audit.Kind}): {string.Join(' ', result.Changed.Count > 0 ? result.Changed : words)}" +
        (audit.Reason is null ? "" : $"; reason: {audit.Reason}") + $"; Active {result.ActiveCount.ToString(CultureInfo.InvariantCulture)}, " +
        $"Dormant {result.DormantCount.ToString(CultureInfo.InvariantCulture)}, limit {result.Limit.ToString(CultureInfo.InvariantCulture)}.";

    private static string Quoted(IReadOnlyList<string> words)
    {
        var shown = string.Join(", ", words.Take(Named).Select(word => "'" + word + "'"));
        return words.Count > Named ? $"{shown} and {words.Count - Named} more" : shown;
    }

    private static CommandOutcome<RegressionEditResponse>? Check(IReadOnlyList<string>? given, string? reasonGiven, string verb,
        out List<string> words, out string? reason)
    {
        reason = reasonGiven?.Trim();
        if (given is null || given.Count == 0) { words = []; return Invalid($"Name at least one word to {verb}."); }
        if (WordsProblem(given, out words) is { } wordProblem) return Invalid(wordProblem);
        if (verb == "restore") return null;
        return ReasonProblem(reason, verb) is { } reasonProblem ? Invalid(reasonProblem) : null;
    }

    /// <summary>Normalizes words to NFD and drops repeats; returns what is wrong with the first bad word, or null.</summary>
    internal static string? WordsProblem(IReadOnlyList<string> given, out List<string> words)
    {
        words = [];
        foreach (var raw in given)
        {
            var form = (raw ?? "").Trim().Normalize(NormalizationForm.FormD);
            if (form.Length == 0) return "A word cannot be empty.";
            if (form.Length > MaxWordLength) return $"A word can be at most {MaxWordLength} characters: '{form[..20]}...'.";
            if (form.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return "A word is one word with no spaces, newlines or control characters.";
            if (!words.Contains(form, StringComparer.Ordinal)) words.Add(form);
        }
        return null;
    }

    /// <summary>What is wrong with a required reason, or null.</summary>
    internal static string? ReasonProblem(string? reason, string verb)
    {
        if (string.IsNullOrEmpty(reason))
            return verb == "remove" ? "Say why the words are deleted: a reason is required." : $"Say why: a reason is required to {verb}.";
        if (reason.Any(char.IsControl)) return "The reason is one line: no newlines or other control characters.";
        return reason.Length > MaxReasonLength ? $"The reason can be at most {MaxReasonLength} characters." : null;
    }

    /// <summary>What is wrong with a name given for <c>--by</c>, or null.</summary>
    internal static string? ByProblem(string? given)
    {
        var by = given?.Trim();
        if (string.IsNullOrEmpty(by)) return null;
        if (by.Any(char.IsControl)) return "The name given by --by is one line: no newlines or other control characters.";
        return by.Length > MaxByLength ? $"The name can be at most {MaxByLength} characters." : null;
    }

    private static CommandOutcome<RegressionEditResponse> Invalid(string message) =>
        CommandOutcome<RegressionEditResponse>.Refused(new Refusal(RefusalCodes.SelectionInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<RegressionEditResponse>? CheckBy(string? given)
    {
        var by = given?.Trim();
        if (string.IsNullOrEmpty(by)) return null;
        if (by.Any(char.IsControl)) return Invalid("The name given by --by is one line: no newlines or other control characters.");
        return by.Length > MaxByLength ? Invalid($"The name can be at most {MaxByLength} characters.") : null;
    }

    private static RegressionAudit Audit(string operation, string? by, RegressionCaller caller, string? reason) =>
        new(operation, string.IsNullOrWhiteSpace(by) ? Environment.UserName : by.Trim(), SourceOf(caller), reason, Now());

    /// <summary>
    /// Who a command-line edit is recorded as: a lane when the run is autonomous or the environment names a lane or agent,
    /// otherwise a person; the name defaults to the agent, then the lane, then the signed-in user.
    /// </summary>
    public static (RegressionCaller Caller, string? By) Identify(Func<string, string?> environment, bool autonomous, string? by)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var agent = environment(CallLog.AgentVariable);
        var lane = environment(CallLog.LaneVariable);
        var named = !string.IsNullOrWhiteSpace(agent) || !string.IsNullOrWhiteSpace(lane);
        var name = !string.IsNullOrWhiteSpace(by) ? by : !string.IsNullOrWhiteSpace(agent) ? agent : lane;
        return (autonomous || named ? RegressionCaller.Lane : RegressionCaller.Person, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
    }

    private static string SourceOf(RegressionCaller caller) => caller == RegressionCaller.Person ? "person" : "lane";

    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
