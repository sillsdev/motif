using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Mcp;

internal static class TrialReviewTools
{
    /// <summary>The answer to a Trial run: the bounded summary of the job's report, or the state it is in.</summary>
    internal static ToolOutcome ReadJob(ServerContext context, string proposal, string job, TimeSpan busyPatience,
        CancellationToken cancellation = default)
    {
        var read = TrialReviewReads.ReadJobAfterWait(context.ProjectPath, context.ProductVersion, proposal, job,
            busyPatience, cancellation, context.JobParserPath,
            reportWait: busyPatience, asker: context.Actor);
        if (!read.Succeeded) return ToolOutcome.Refused(read.Refusal!);
        var answer = ProposalTrialReads.Summarize(context.ProjectPath, read.Value!, context.Actor,
            context.JobParserPath);
        return answer.Succeeded ? ToolOutcome.Ok(JsonNode.Parse(answer.Value!.Json)!, jobId: job) : ToolOutcome.Refused(answer.Refusal!);
    }
}
