using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>
/// Ambiguity patterns for the Grammar Guide (#1455). A pattern is an item under the Guide section that explains it, with one child
/// item per concurrent form, each linking the morphological analyses in surface order. Staging writes Proposal operations a person
/// applies; reading is <c>query guide</c>. A pattern is evidence of what a section says and approves nothing.
/// </summary>
public static class GuidePatternCommands
{
    /// <summary>Stages a pattern: validates the forms and narrowing, then writes one Draft operation that makes the pattern and its forms.</summary>
    public static CommandOutcome<GuidePatternAddResponse> Add(GuidePatternAddRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.Section))
            return Refuse<GuidePatternAddResponse>(RefusalCodes.GuideCiteRequired, FailureReason.InvalidArgument,
                "Name the Guide section that explains the ambiguity: guide pattern add <section-id> <form> <form>.");
        if (request.Forms is null || request.Forms.Count < GuidePatternBlock.MinForms || request.Forms.Any(string.IsNullOrWhiteSpace))
            return Refuse<GuidePatternAddResponse>(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument,
                $"Give at least {GuidePatternBlock.MinForms} concurrent forms, each the canonical ids of its analyses joined by +, or {GuidePatternBlock.NoneForm}.");
        var guard = GuideBaseline.Guard<GuidePatternAddResponse>(request.ProjectPath, "stage a pattern");
        if (guard is not null) return guard;
        var staged = ProposalCommands.StageGuidePattern(request with { Section = request.Section.Trim() },
            string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim(), actor);
        return staged.Succeeded
            ? CommandOutcome<GuidePatternAddResponse>.Success(new GuidePatternAddResponse(staged.Value!.Id, staged.Value.Section,
                staged.Value.Abbreviation, staged.Value.Forms, staged.Value.Stamp, staged.Value.DraftName, staged.Value.Operations))
            : CommandOutcome<GuidePatternAddResponse>.Refused(staged.Refusal!);
    }

    /// <summary>Stages the retirement of a pattern: a mark in its block. An agent retires only its own patterns.</summary>
    public static CommandOutcome<GuidePatternRetireResponse> Retire(GuidePatternRetireRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.Pattern))
            return Refuse<GuidePatternRetireResponse>(RefusalCodes.GuidePatternNotFound, FailureReason.NotFound,
                "Name the pattern item: guide pattern retire <pattern-id>.");
        var guard = GuideBaseline.Guard<GuidePatternRetireResponse>(request.ProjectPath, "retire a pattern");
        if (guard is not null) return guard;
        var staged = ProposalCommands.StageGuidePatternRetire(request.ProjectPath, request.Pattern.Trim(),
            string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim(), actor);
        return staged.Succeeded
            ? CommandOutcome<GuidePatternRetireResponse>.Success(new GuidePatternRetireResponse(staged.Value!.Pattern, staged.Value.DraftName, staged.Value.Operations))
            : CommandOutcome<GuidePatternRetireResponse>.Refused(staged.Refusal!);
    }

    /// <summary>Stages the approval of a pattern to the person tier: a mark in its block with who and when. Only a person approves.</summary>
    public static CommandOutcome<GuidePatternApproveResponse> Approve(GuidePatternApproveRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.Pattern))
            return Refuse<GuidePatternApproveResponse>(RefusalCodes.GuidePatternNotFound, FailureReason.NotFound,
                "Name the pattern item: guide pattern approve <pattern-id>.");
        var guard = GuideBaseline.Guard<GuidePatternApproveResponse>(request.ProjectPath, "approve a pattern");
        if (guard is not null) return guard;
        var staged = ProposalCommands.StageGuidePatternApprove(request.ProjectPath, request.Pattern.Trim(),
            string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim(), actor);
        return staged.Succeeded
            ? CommandOutcome<GuidePatternApproveResponse>.Success(new GuidePatternApproveResponse(staged.Value!.Pattern, staged.Value.DraftName, staged.Value.Operations))
            : CommandOutcome<GuidePatternApproveResponse>.Refused(staged.Refusal!);
    }

    /// <summary>
    /// Stages one scoped batch reaffirm (#1459): every pattern this Draft makes stale, or every stale pattern of one section, is restamped to
    /// the Draft's after-state with a required one-line reason. An agent or a person may; the reason shows in the next Trial report.
    /// </summary>
    public static CommandOutcome<GuideReaffirmResponse> Reaffirm(GuideReaffirmRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var reason = (request.Reason ?? "").Trim();
        if (!GuidePatternBlock.IsOneLine(reason) || reason.Length > GuidePatternBlock.MaxReasonLength)
            return Refuse<GuideReaffirmResponse>(RefusalCodes.GuidePatternReasonRequired, FailureReason.InvalidArgument,
                $"A reaffirmation needs a reason: one line of at most {GuidePatternBlock.MaxReasonLength} characters saying why the pattern still holds. " +
                "Repeat the call with --reason \"<why>\".");
        var guard = GuideBaseline.Guard<GuideReaffirmResponse>(request.ProjectPath, "reaffirm patterns");
        if (guard is not null) return guard;
        var staged = ProposalCommands.StageGuideReaffirm(request.ProjectPath, reason,
            string.IsNullOrWhiteSpace(request.Section) ? null : request.Section.Trim(),
            string.IsNullOrWhiteSpace(request.Draft) ? null : request.Draft.Trim(), actor);
        return staged.Succeeded
            ? CommandOutcome<GuideReaffirmResponse>.Success(new GuideReaffirmResponse(reason, staged.Value!.Patterns, staged.Value.Total, staged.Value.DraftName, staged.Value.Operations))
            : CommandOutcome<GuideReaffirmResponse>.Refused(staged.Refusal!);
    }

    private static CommandOutcome<T> Refuse<T>(string code, FailureReason reason, string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message));
}
