using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

internal sealed record IntentsDocument(string Text, int Rows, string? InexactReason);

public static partial class ProposalCommands
{
    /// <summary>The one <c>--select</c> value of <c>show</c>.</summary>
    public const string ShowSelectIntents = "intents";

    /// <summary>The most bytes of intents a reply carries; a larger document goes to a file with <c>--out</c>.</summary>
    public const int ShowIntentsReplyBudgetBytes = 8192;

    private static readonly JsonSerializerOptions IntentFileOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static Refusal? ShowSelectRefusal(ShowProposalRequest request)
    {
        if (request.Select is null)
            return request.Records is not null && request.OutPath is not null
                ? new Refusal(RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument,
                    "--out writes the operations, so it cannot be combined with --records.", Fact(("out", request.OutPath)))
                : request.Force && request.OutPath is null
                    ? new Refusal(RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument,
                        "--force goes with --out.", Fact(("force", "true")))
                    : null;
        string? problem = request.Select != ShowSelectIntents ? $"'{request.Select}' is not a --select value of show. Use: {ShowSelectIntents}."
            : request.WithCurrent || request.Records is not null ? "--select intents cannot be combined with --current or --records."
            : null;
        return problem is null ? null : new Refusal(RefusalCodes.ProposalSelectInvalid, FailureReason.InvalidArgument,
            problem, Fact(("select", request.Select)));
    }

    // The header with the intents, in a file when --out is given and otherwise in the reply if they fit its budget.
    private static CommandOutcome<ProposalDetailProjection> ShowIntents(
        ShowProposalRequest request, ProposalDetailProjection detail, SIL.Motif.Contract.Model.Proposal content, Actor actor)
    {
        var exported = ExportIntents(detail.ProposalId, content);
        if (!exported.Succeeded) return CommandOutcome<ProposalDetailProjection>.Refused(exported.Refusal!);
        var (text, rows, inexact) = exported.Value!;
        var header = detail with
        {
            Rationale = null, Comments = null, Operations = [], ExtensionsJson = null, AppliedRecord = null,
            CommentsChanged = false,
            Replay = inexact is null ? "exact" : "ids-may-differ", ReplayReason = inexact,
        };
        var bytes = new UTF8Encoding(false).GetBytes(text);
        if (request.OutPath is null)
        {
            if (bytes.Length > ShowIntentsReplyBudgetBytes)
                return CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(RefusalCodes.ProposalIntentsOverBudget,
                    FailureReason.Refused,
                    $"The {rows} intents take {bytes.Length} bytes, over the {ShowIntentsReplyBudgetBytes}-byte reply budget. " +
                    "Write them to a file with --out <file>.",
                    Fact(("proposal", detail.ProposalId), ("bytes", bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        ("budgetBytes", ShowIntentsReplyBudgetBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        ("rows", rows.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
            using var document = JsonDocument.Parse(text);
            return CommandOutcome<ProposalDetailProjection>.Success(header with { Intents = document.RootElement.Clone() });
        }
        string fullPath;
        try
        {
            fullPath = MachineScope.FullPath(request.OutPath);
            if (File.Exists(fullPath) && !request.Force)
                return CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(RefusalCodes.ProposalIntentsOutUnwritable,
                    FailureReason.InvalidArgument, $"--out '{fullPath}' exists. Pass --force to replace it.", Fact(("out", fullPath))));
            if (OutFileGuard.WriteFile(fullPath, bytes, request.Force, request.FwDataPath, actor) is { } blocked)
                return CommandOutcome<ProposalDetailProjection>.Refused(blocked);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(RefusalCodes.ProposalIntentsOutUnwritable,
                FailureReason.InvalidArgument, $"--out '{request.OutPath}' could not be written: {exception.Message}",
                Fact(("out", request.OutPath))));
        }
        return CommandOutcome<ProposalDetailProjection>.Success(header with
        {
            Out = new OutReceipt(fullPath, "json", rows, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))),
        });
    }

    /// <summary>
    /// The intents that made a Proposal, in the order they ran, as the document <c>compose-batch</c> reads. Each entry
    /// carries the intent as authored, its <c>as</c> label and its citation, so the same file composed on a project that
    /// started where this one did gives the same operations.
    /// </summary>
    internal static CommandOutcome<IntentsDocument> ExportIntents(string proposalId, SIL.Motif.Contract.Model.Proposal content)
    {
        var entries = new List<JsonNode>();
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var unreplayable = new List<string>();
        var calls = new HashSet<int>();
        var positionsMatch = true;
        var recordedPositions = true;
        var places = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var at = 0; at < content.Operations.Count; at++) places.TryAdd(content.Operations[at].OperationId.Value, at);
        if (content.Extensions is { ValueKind: JsonValueKind.Object } extensions &&
            extensions.TryGetProperty("composers", out var composers) && composers.ValueKind == JsonValueKind.Array)
            foreach (var entry in composers.EnumerateArray())
            {
                var composer = entry.TryGetProperty("composer", out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() : null;
                var verb = composer is null ? null : ComposerVerbNames.Of(composer);
                var ids = entry.TryGetProperty("operationIds", out var recorded) && recorded.ValueKind == JsonValueKind.Array
                    ? recorded.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).ToArray()
                    : [];
                var intent = entry.TryGetProperty("authored", out var authored) ? authored
                    : entry.TryGetProperty("input", out var input) ? input : default;
                if (verb is null || !DraftComposers.ContainsKey(verb) || intent.ValueKind != JsonValueKind.Object)
                {
                    unreplayable.AddRange(ids);
                    continue;
                }
                covered.UnionWith(ids);
                if (entry.TryGetProperty("composeCall", out var call) && call.ValueKind == JsonValueKind.Number &&
                    entry.TryGetProperty("position", out var position) && position.ValueKind == JsonValueKind.Number)
                {
                    calls.Add(call.GetInt32());
                    positionsMatch &= position.GetInt32() == entries.Count;
                }
                else recordedPositions = false;
                var item = new JsonObject { ["verb"] = verb };
                if (entry.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String)
                    item["as"] = label.GetString();
                item["intent"] = JsonNode.Parse(intent.GetRawText());
                var first = ids.Where(places.ContainsKey).Select(id => (int?)places[id]).Min();
                var cited = first is { } found ? content.Operations[found] : null;
                if (cited is not null && OperationCitation.FromProvenance(cited.Provenance) is { } citation)
                {
                    var cite = new JsonObject { ["source"] = citation.Source };
                    if (citation.Locator is not null) cite["locator"] = citation.Locator;
                    item["citation"] = cite;
                }
                entries.Add(item);
            }
        var missing = content.Operations.Count(operation => !covered.Contains(operation.OperationId.Value));
        if (entries.Count == 0 || missing > 0)
            return CommandOutcome<IntentsDocument>.Refused(new Refusal(RefusalCodes.ProposalIntentsUnreplayable,
                FailureReason.Refused,
                entries.Count == 0
                    ? "No intent made this Proposal's changes, so there is nothing to replay."
                    : $"{missing} of its {content.Operations.Count} operations came from no compose-batch intent, so its intents would not replay it.",
                Fact(("proposal", proposalId), ("operationsWithoutIntent", missing.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        var builder = new StringBuilder("{\"intents\": [\n");
        builder.AppendJoin(",\n", entries.Select(item => "  " + item.ToJsonString(IntentFileOptions)));
        builder.Append("\n]}\n");
        var inexact = !recordedPositions ? "the Proposal records no batch positions (composed before they were kept)"
            : calls.Count > 1 ? "it was built from several compose calls, and created ids depend on position in one batch"
            : !positionsMatch ? "a later intent replaced an earlier one or a step added nothing, which shifts positions and so created ids"
            : null;
        return CommandOutcome<IntentsDocument>.Success(new IntentsDocument(builder.ToString(), entries.Count, inexact));
    }
}
