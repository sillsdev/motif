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
/// word list with one refused word changes nothing. It records who, when and why, reports the Active count against the
/// word limit without enforcing it, and is never run by a Trial, Assessment or Apply on its own. Direct edits touch only
/// Motif's own store, never the FieldWorks project (ADR 0011).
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
        return Run(request.ProjectPath, words, audit, repository => repository.AddWords(words, audit));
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
        return Run(request.ProjectPath, words, audit, repository => repository.RestoreWords(words, audit));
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
            var result = edit(new RegressionSelectionRepository(database));
            if (result.Missing.Count > 0)
                return Refuse(RefusalCodes.SelectionRegressionWordNotFound, FailureReason.NotFound,
                    $"Nothing was changed. {Quoted(result.Missing)} {(result.Missing.Count == 1 ? "is" : "are")} not in the Regression Selection.",
                    result.Missing);
            if (result.WrongState.Count > 0)
            {
                var (state, advice) = action == "restore"
                    ? ("Active", "Restore takes Dormant words only.")
                    : ("Dormant", "Set aside takes Active words only; restore it first if it should come back.");
                return Refuse(RefusalCodes.SelectionRegressionWordState, FailureReason.Refused,
                    $"Nothing was changed. {Quoted(result.WrongState)} {(result.WrongState.Count == 1 ? "is" : "are")} already {state}. {advice}",
                    result.WrongState);
            }
            ProjectDiagnosticLog.AppendLine(projectPath, LogLine(audit, words, result));
            return CommandOutcome<RegressionEditResponse>.Success(new RegressionEditResponse(action, result.Changed,
                result.Unchanged, audit.Reason, audit.By, audit.Kind, audit.Utc, result.Created, result.ActiveCount, result.DormantCount, result.Limit,
                result.Limit - result.ActiveCount));
        });
    }

    private static string LogLine(RegressionAudit audit, List<string> words, RegressionEditResult result) =>
        $"Regression Selection {audit.Operation} by {audit.By} ({audit.Kind}): {string.Join(' ', result.Changed.Count > 0 ? result.Changed : words)}" +
        (audit.Reason is null ? "" : $"; reason: {audit.Reason}") + $"; Active {result.ActiveCount.ToString(CultureInfo.InvariantCulture)}, " +
        $"Dormant {result.DormantCount.ToString(CultureInfo.InvariantCulture)}, limit {result.Limit.ToString(CultureInfo.InvariantCulture)}.";

    private static string Quoted(IReadOnlyList<string> words)
    {
        var shown = string.Join(", ", words.Take(Named).Select(word => "'" + word + "'"));
        return words.Count > Named ? $"{shown} and {words.Count - Named} more" : shown;
    }

    private static CommandOutcome<RegressionEditResponse> Refuse(string code, FailureReason reason, string message,
        IReadOnlyList<string> words) => CommandOutcome<RegressionEditResponse>.Refused(new Refusal(code, reason, message,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["words"] = string.Join(' ', words) }));

    private static CommandOutcome<RegressionEditResponse>? Check(IReadOnlyList<string>? given, string? reasonGiven, string verb,
        out List<string> words, out string? reason)
    {
        words = [];
        reason = reasonGiven?.Trim();
        if (given is null || given.Count == 0) return Invalid($"Name at least one word to {verb}.");
        foreach (var raw in given)
        {
            var form = (raw ?? "").Trim().Normalize(NormalizationForm.FormD);
            if (form.Length == 0) return Invalid("A word cannot be empty.");
            if (form.Length > MaxWordLength) return Invalid($"A word can be at most {MaxWordLength} characters: '{form[..20]}...'.");
            if (form.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return Invalid("A word is one word with no spaces, newlines or control characters.");
            if (!words.Contains(form, StringComparer.Ordinal)) words.Add(form);
        }
        if (verb == "restore") return null;
        if (string.IsNullOrEmpty(reason))
            return Invalid(verb == "remove"
                ? "Say why the words are deleted: a reason is required."
                : $"Say why: a reason is required to {verb}.");
        if (reason.Any(char.IsControl)) return Invalid("The reason is one line: no newlines or other control characters.");
        return reason.Length > MaxReasonLength ? Invalid($"The reason can be at most {MaxReasonLength} characters.") : null;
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
