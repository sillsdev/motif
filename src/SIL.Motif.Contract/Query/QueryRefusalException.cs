using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query;

/// <summary>A query was refused with a typed code; the commands that run a query turn it into that refusal unchanged.</summary>
/// <param name="refusal">The refusal the caller reports.</param>
public sealed class QueryRefusalException(Refusal refusal) : ArgumentException(refusal.Message)
{
    /// <summary>The refusal to report.</summary>
    public Refusal Refusal { get; } = refusal;

    internal static QueryRefusalException OpTypeMismatch(string field, string op, string columnType) => new(new Refusal(
        RefusalCodes.QueryOpTypeMismatch, FailureReason.InvalidArgument,
        $"The {op} op does not fit {field}, which is a {columnType} column.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = field, ["op"] = op, ["columnType"] = columnType }));

    internal static QueryRefusalException RegexTooLong(int length) => new(new Refusal(
        RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
        $"The regular expression is {length} characters; at most {FormQuery.MaximumRegexLength} are allowed.",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["length"] = length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["maximum"] = FormQuery.MaximumRegexLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }));

    internal static QueryRefusalException AsOfInDocument(string name, IReadOnlyList<string> keys) => new(new Refusal(
        RefusalCodes.QueryDocumentInvalid, FailureReason.InvalidArgument,
        $"{name} is not a key of a query document; the grammar state to read is its at key: \"at\":\"baseline\" or \"at\":\"<proposalId>\", and \"vs\":\"baseline\" reads the second side.",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["path"] = name, ["use"] = "at", ["atValues"] = RefusalText.JsonArray(["baseline", "<proposalId>", "trial:<jobId>"]),
            ["allowedKeys"] = RefusalText.JsonArray(keys),
        }));

    internal static QueryRefusalException ScorerInDocument(string name) => new(new Refusal(
        RefusalCodes.QueryDocumentInvalid, FailureReason.InvalidArgument,
        $"{name} is a field of a hypothesis test document, not of a query; put it in the query member of a file for hypothesis test --file.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = name, ["use"] = "hypothesis test --file" }));

    internal static QueryRefusalException UnknownGroupColumns(IReadOnlyList<string> unknown, string source) => new(new Refusal(
        RefusalCodes.QueryInvalid, FailureReason.InvalidArgument,
        $"{string.Join(", ", unknown)} {(unknown.Count == 1 ? "is not a column" : "are not columns")} of the {source} source, so a group cannot use {(unknown.Count == 1 ? "it" : "them")}. " +
        $"Group on one of: {string.Join(", ", QuerySources.Columns(source).Select(column => column.Name))}.",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["source"] = source, ["refused"] = RefusalText.JsonArray(unknown),
            ["groupColumns"] = RefusalText.JsonArray(QuerySources.Columns(source).Select(column => column.Name)),
        }));

    internal static QueryRefusalException NotYetAvailable(string kind) => new(new Refusal(
        RefusalCodes.QueryNotYetAvailable, FailureReason.Refused,
        $"The {kind} predicate is not yet available; this release runs and, or, not and field predicates.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = kind }));

    internal static QueryRefusalException DocumentInvalid(string message, string? path = null) => new(new Refusal(
        RefusalCodes.QueryDocumentInvalid, FailureReason.InvalidArgument, message,
        path is null ? null : new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path }));

    /// <summary>A <c>phon</c> or <c>env</c> predicate ran with no grammar; corpus mode names <c>--at</c>.</summary>
    public static QueryRefusalException PhonNeedsGrammar() => new(new Refusal(
        RefusalCodes.QueryPhonNeedsGrammar, FailureReason.InvalidArgument,
        "phon and env segment words and name natural classes with a grammar, and this query has none. " +
        "Pass --at file:<path> (the FieldWorks project or snapshot PanGloss loads), or --at baseline with --project <fwdata>.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = "--at" }));

    /// <summary>The installed PanGloss cannot match patterns.</summary>
    public static QueryRefusalException PhonUnavailable(string needed, string detail) => new(new Refusal(
        RefusalCodes.QueryPhonUnavailable, FailureReason.Refused,
        $"phon and env need {needed}; the installed PanGloss cannot match patterns: {detail}.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["needs"] = needed, ["detail"] = detail }));

    /// <summary>PanGloss refused a pattern with a typed code; its own fields ride along as facts.</summary>
    public static QueryRefusalException PhonPatternRefused(string message, IReadOnlyDictionary<string, string> facts) => new(new Refusal(
        RefusalCodes.QueryPhonPatternRefused, FailureReason.InvalidArgument, message, facts));

    /// <summary>The resident PanGloss failed or sent something unreadable.</summary>
    public static QueryRefusalException PhonFailed(string message) => new(new Refusal(
        RefusalCodes.QueryPhonFailed, FailureReason.Refused, message));
}
