using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

internal static class WordDecisionRenderer
{
    public static string RenderImport(ImportWordDecisionsResponse response)
    {
        var text = new StringBuilder();
        var counts = response.Counts;
        text.AppendLine($"{counts.Written:N0} written, {counts.AlreadyThere:N0} already there, {counts.Held:N0} held, " +
            $"{counts.Gone:N0} gone, {counts.PersonDecided:N0} a person decided, {counts.NewerStands:N0} newer stands, " +
            $"{counts.Refused:N0} refused, {counts.NotADecision:N0} not a decision" +
            (counts.DecidedDifferently > 0
                ? $"; {counts.DecidedDifferently:N0} written where another Source decided differently."
                : "."));
        foreach (var row in response.Rows)
            text.AppendLine($"  line {row.Line}  {row.Word}  {row.State}: {row.Why}");
        if (response.Unlisted > 0)
            text.AppendLine($"  and {response.Unlisted:N0} more; --report <file.jsonl> lists every row.");
        foreach (var notice in response.Notices) text.AppendLine(notice);
        if (response.Report is { } report) text.AppendLine($"Every row is in {report.Path}.");
        text.AppendLine(response.Draft is { } draft
            ? $"Staged {response.Operations:N0} operations in the Draft '{draft}'. Next: motif proposal rationale and proposal black, then finalize, dry-run and apply."
            : response.Operations > 0
                ? "Nothing was staged. Next: motif new, then this command with --draft <name>."
                : "Nothing to write.");
        return text.ToString();
    }

    public static string RenderExport(ExportWordDecisionsResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Wrote {response.File.Rows:N0} rows to {response.File.Path}: {response.Person:N0} a person's, " +
            $"{response.Agent:N0} an agent's, of them {response.NotDecisions:N0} names or loans, which an import does not write.");
        foreach (var notice in response.Notices) text.AppendLine(notice);
        text.AppendLine("Next: read the file, then motif word-decision import <file.jsonl> --project <fwdata> --source <id>.");
        return text.ToString();
    }
}
