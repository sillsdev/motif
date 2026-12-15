using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Cli.Rendering;

/// <summary>
/// Tells the caller of a verb that Motif upgraded a project store on the way: one notice line, and under
/// <c>--json</c> an <c>upgrade</c> object in the result, so an agent reading only the result still learns it.
/// </summary>
internal static class StoreUpgradeReport
{
    public static CommandResult Apply(IReadOnlyList<StoreUpgradeNotice> notices, CommandResult result, bool asJson)
    {
        if (notices.Count == 0) return result;
        foreach (var notice in notices) InvocationOutput.Notice(NoticeKinds.Upgrade, Line(notice));
        if (!asJson || result.ExitCode != 0 || JsonNodeOrNull(result.Output) is not JsonObject envelope) return result;
        var described = notices.Select(Describe).ToArray();
        envelope[notices.Count == 1 ? "upgrade" : "upgrades"] = notices.Count == 1 ? described[0] : new JsonArray(described);
        return result with { Output = envelope.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine };
    }

    /// <summary>The standard-error line for one upgrade.</summary>
    internal static string Line(StoreUpgradeNotice notice) =>
        $"Upgraded store schema {notice.FromSchema} -> {notice.ToSchema}; backup: {notice.BackupDirectory ?? "none"}; " +
        "dropped: " + (notice.DroppedCounts.Any(pair => pair.Value > 0)
            ? string.Join(", ", notice.DroppedCounts.Where(pair => pair.Value > 0).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key} ({pair.Value})"))
            : "none") + RebuildClause(notice) + KeptClause(notice);

    private static string KeptClause(StoreUpgradeNotice notice) =>
        notice.Kept.Count == 0 ? "" : "; kept: " + string.Join(", ", notice.Kept.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key} ({pair.Value})"));

    private static string RebuildClause(StoreUpgradeNotice notice) =>
        notice.Rebuild.Count == 0 ? "" : "; rebuild: " + string.Join("; ", notice.Rebuild.Select(result =>
            result.Command is null ? $"{result.What}: nothing to run" : $"{result.What}: {result.Command}"));

    private static JsonObject Describe(StoreUpgradeNotice notice) => new()
    {
        ["storePath"] = notice.StorePath,
        ["fromSchema"] = notice.FromSchema,
        ["toSchema"] = notice.ToSchema,
        ["backupPath"] = notice.BackupDirectory,
        ["receiptPath"] = notice.ReceiptPath,
        ["dropped"] = JsonSerializer.SerializeToNode(notice.DroppedCounts),
        ["kept"] = JsonSerializer.SerializeToNode(notice.Kept),
        ["rebuild"] = JsonSerializer.SerializeToNode(notice.Rebuild.Select(result =>
            new { what = result.What, rows = result.Rows, command = result.Command })),
        ["message"] = notice.Message,
    };

    private static JsonNode? JsonNodeOrNull(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
