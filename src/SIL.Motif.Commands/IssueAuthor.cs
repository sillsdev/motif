using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Commands;

/// <summary>
/// Who a write into the project is recorded as: an issue, a Guide pattern or a Guide source. The project file is published with the project, so this never holds the account or
/// git identity: only a name the caller gave, the agent or lane name, or that a person or agent wrote at the CLI.
/// </summary>
internal sealed record IssueAuthor(string By, bool IsAgent, string? Session)
{
    public static IssueAuthor From(Actor actor, string? person)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.McpCaller is { } mcp) return new(mcp, true, mcp[(mcp.LastIndexOf('/') + 1)..]);
        var name = Named(person) ?? Named(MotifSettings.Text(MotifSettings.Agent)) ?? Named(MotifSettings.Text(MotifSettings.Lane));
        var kind = actor.IsAgent ? "cli-agent" : "cli";
        return new(name is null ? kind : kind + ":" + name, actor.IsAgent, Named(MotifSettings.Text(MotifSettings.Session)));
    }

    public static Refusal? Refuse(Actor actor, string? person)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (person is null) return null;
        var problem = actor.IsAgent ? "--person names a person, so an agent cannot give it."
            : string.IsNullOrWhiteSpace(person) || person.IndexOfAny(['\n', '\r', '\u2028', '\u2029']) >= 0 ? "A person's name is one line of text."
            : null;
        return problem is null ? null : new Refusal(RefusalCodes.IssueInvalid, FailureReason.InvalidArgument, problem);
    }

    private static string? Named(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
