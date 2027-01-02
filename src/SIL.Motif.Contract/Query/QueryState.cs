using System.Diagnostics.CodeAnalysis;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query;

/// <summary>The kinds of grammar state <c>--at</c> and <c>--vs</c> name.</summary>
public enum QueryStateKind
{
    /// <summary>The captured Baseline.</summary>
    Baseline,
    /// <summary>A Proposal: its Trial copy when current, else a scratch build.</summary>
    Proposal,
    /// <summary>A Draft, estimated from the Baseline's parse index.</summary>
    Draft,
    /// <summary>One Trial's frozen copy and retained evidence.</summary>
    Trial,
    /// <summary>A grammar file with no Motif store.</summary>
    File,
    /// <summary>The Baseline minus some objects, estimated from the parse index.</summary>
    Retire,
    /// <summary>A file of approved readings in the linguist-oracle format, compared with the parse; only <c>--vs</c> takes it.</summary>
    Approved,
    /// <summary>A words export an earlier build wrote with <c>--format export</c>, compared with the parse; only <c>--vs</c> of the words subject takes it.</summary>
    Export,
    /// <summary>One stored Assessment's saved readings; only <c>--in</c> of the readings subject takes it.</summary>
    Assessment,
}

/// <summary>One grammar state a read is asked at: <c>baseline</c>, a Proposal id, <c>draft:</c>, <c>trial:</c>, <c>file:</c> or <c>retire:</c>.</summary>
/// <param name="Kind">Which state.</param>
/// <param name="Value">The Proposal id, Draft name, Trial job id, file path or comma-separated ids; empty for the Baseline.</param>
public sealed record QueryState(QueryStateKind Kind, string Value)
{
    /// <summary>The Baseline.</summary>
    public const string BaselineText = "baseline";

    /// <summary>The spelling of a state, as <c>--at</c> takes it.</summary>
    public override string ToString() => Kind switch
    {
        QueryStateKind.Baseline => BaselineText,
        QueryStateKind.Proposal => Value,
        QueryStateKind.Draft => "draft:" + Value,
        QueryStateKind.Trial => "trial:" + Value,
        QueryStateKind.File => "file:" + Value,
        QueryStateKind.Approved => "approved:" + Value,
        QueryStateKind.Export => "export:" + Value,
        QueryStateKind.Assessment => "assessment:" + Value,
        _ => "retire:" + Value,
    };

    /// <summary>The spellings of the states a read takes, for a refusal to list.</summary>
    public static IReadOnlyList<string> Spellings(IReadOnlyCollection<QueryStateKind> allowed) =>
    [
        .. allowed.Select(kind => kind switch
        {
            QueryStateKind.Baseline => BaselineText,
            QueryStateKind.Proposal => "<proposalId>",
            QueryStateKind.Draft => "draft:<name>",
            QueryStateKind.Trial => "trial:<jobId>",
            QueryStateKind.File => "file:<fwdata>",
            QueryStateKind.Approved => "approved:<file.jsonl>",
            QueryStateKind.Export => "export:<file>",
            QueryStateKind.Assessment => "assessment:<id>",
            _ => "retire:<ids>",
        }),
    ];

    /// <summary>Reads one state; a value the read does not take is refused with the states it does.</summary>
    /// <param name="flag">The flag the value came from, <c>at</c> or <c>vs</c>.</param>
    /// <param name="text">The value.</param>
    /// <param name="allowed">The states this read takes.</param>
    /// <param name="next">A worked call a caller can copy.</param>
    /// <param name="state">The state when it reads.</param>
    /// <param name="refusal">Why it does not, otherwise.</param>
    public static bool TryParse(string flag, string? text, IReadOnlyCollection<QueryStateKind> allowed, string next,
        [NotNullWhen(true)] out QueryState? state, [NotNullWhen(false)] out Refusal? refusal)
    {
        state = null;
        var value = text?.Trim() ?? "";
        QueryState? parsed = null;
        if (value == BaselineText) parsed = new QueryState(QueryStateKind.Baseline, "");
        else if (Prefixed(value, "draft:", QueryStateKind.Draft) is { } draft) parsed = draft;
        else if (Prefixed(value, "trial:", QueryStateKind.Trial) is { } trial) parsed = trial;
        else if (Prefixed(value, "file:", QueryStateKind.File) is { } file) parsed = file;
        else if (Prefixed(value, "retire:", QueryStateKind.Retire) is { } retire) parsed = retire;
        else if (Prefixed(value, "approved:", QueryStateKind.Approved) is { } approved) parsed = approved;
        else if (Prefixed(value, "export:", QueryStateKind.Export) is { } export) parsed = export;
        else if (Prefixed(value, "assessment:", QueryStateKind.Assessment) is { } assessment) parsed = assessment;
        else if (value.Length > 0 && !IsPosition(value)) parsed = new QueryState(QueryStateKind.Proposal, value);
        if (parsed is not null && allowed.Contains(parsed.Kind))
        {
            state = parsed;
            refusal = null;
            return true;
        }
        var spellings = Spellings(allowed);
        var message = parsed is null && IsPosition(value)
            ? $"--{flag} names a grammar state ({string.Join(", ", spellings)}); '{value}' is a morph position, which --{flag} meant before and no longer does."
            : parsed is null
                ? $"--{flag} names a grammar state ({string.Join(", ", spellings)}); '{value}' is none of them."
                : $"This read does not take --{flag} {parsed.Kind.ToString().ToLowerInvariant()} states; it takes {string.Join(", ", spellings)}" +
                  (parsed.Kind == QueryStateKind.Draft && allowed.Contains(QueryStateKind.Proposal)
                      ? " (for a Draft, pass its Proposal id)." : ".");
        refusal = new Refusal(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument, message,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["flag"] = flag, ["value"] = value, ["allowed"] = RefusalText.JsonArray(spellings), ["next"] = next,
            });
        return false;
    }

    /// <summary>
    /// Checks that a <see cref="QueryStateKind.Proposal"/> value is a canonical Proposal id, naming the forms
    /// <paramref name="allowed"/> accepts (and noting when <c>draft:&lt;name&gt;</c> is not taken).
    /// </summary>
    public static bool TryValidateProposalId(string flag, QueryState state, IReadOnlyCollection<QueryStateKind> allowed,
        [NotNullWhen(false)] out Refusal? refusal)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Kind != QueryStateKind.Proposal || CanonicalId.TryParse(state.Value, out _))
        {
            refusal = null;
            return true;
        }
        var spellings = Spellings(allowed);
        var names = spellings.Select(spelling => spelling == "<proposalId>" ? "a Proposal id" : spelling).ToArray();
        var list = names.Length switch { 0 => "", 1 => names[0], _ => $"{string.Join(", ", names[..^1])} or {names[^1]}" };
        var draftNote = !allowed.Contains(QueryStateKind.Draft) && allowed.Contains(QueryStateKind.Proposal)
            ? " (draft:<name> is not taken here; for a Draft, pass its Proposal id)"
            : "";
        refusal = new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
            $"'{state.Value}' is not a Proposal id; --{flag} takes {list}{draftNote}.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["flag"] = flag, ["value"] = state.Value, ["allowed"] = RefusalText.JsonArray(spellings),
            });
        return false;
    }

    private static QueryState? Prefixed(string value, string prefix, QueryStateKind kind) =>
        value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length
            ? new QueryState(kind, value[prefix.Length..]) : null;

    // The old --at took final or initial; a bare number is never a Proposal id.
    private static bool IsPosition(string value) =>
        value is "final" or "initial" || value.All(char.IsAsciiDigit);

    /// <summary>The path of a <c>file:</c> state, or null when the text is another state.</summary>
    public static string? FilePathOf(string? text) =>
        Prefixed(text?.Trim() ?? "", "file:", QueryStateKind.File)?.Value;

    /// <summary>The state text with a <c>file:</c> path replaced by <paramref name="map"/> of it; any other state is unchanged.</summary>
    public static string? MapFile(string? text, Func<string, string> map) =>
        FilePathOf(text) is { } path ? "file:" + map(path) : text;
}
