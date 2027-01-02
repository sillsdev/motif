using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;

namespace SIL.Motif.Host.Parsimony;

/// <summary>Produces the stored Parsimony report from its frozen grammar facts and Motif evidence files.</summary>
public sealed class ParsimonyReportProducer : IReportProducer
{
    /// <summary>The report registry key for the Parsimony report.</summary>
    public const string KindName = "parsimony";

    /// <inheritdoc />
    public string Kind => KindName;

    /// <inheritdoc />
    public string Description => "Advisory findings from captured Baseline or candidate grammar evidence.";

    /// <inheritdoc />
    public RenderedReport Produce(ReportInput input, ReportQuery query, IAssessorCatalog assessors)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(assessors);
        if (!string.IsNullOrWhiteSpace(query.Word))
            throw new ReportRefusalException(KindName,
                "--word narrows a correctness report; a parsimony report covers the whole bundle.");
        if (!string.IsNullOrWhiteSpace(query.Text))
            throw new ReportRefusalException(KindName,
                "--text is not supported by a parsimony report; a parsimony report covers the whole bundle.");
        if (input is not ReportInput.Parsimony parsimony)
            throw new ReportRefusalException(KindName,
                "A Parsimony report needs a frozen Baseline evidence bundle, not an Assessment input.");
        if (parsimony.GrammarFactsPath is null || parsimony.EvidencePath is null)
            throw new ReportRefusalException(KindName,
                "A Parsimony report needs the closed grammar-facts and evidence files from its bundle.");
        using var session = new ParsimonyQuerySession(parsimony.GrammarFactsPath, parsimony.EvidencePath,
            parsimony.Inputs);
        return Produce(parsimony, session);
    }

    /// <summary>
    /// Renders from a session the caller already opened over the same files, so a job that has just verified
    /// the bundle does not verify it a second time. The session's constructor remains the only verification.
    /// </summary>
    /// <param name="input">The Parsimony input whose bundle the session was opened over.</param>
    /// <param name="session">The verifying session; the caller keeps ownership and disposes it.</param>
    public RenderedReport Produce(ReportInput input, ParsimonyQuerySession session) =>
        Produce(input, session, CancellationToken.None);

    /// <summary>Renders from the caller's verifying session under a cancellation token.</summary>
    /// <param name="input">The Parsimony input whose bundle the session was opened over.</param>
    /// <param name="session">The verifying session; the caller keeps ownership and disposes it.</param>
    /// <param name="cancellation">Interrupts the running statement and stops each later one before it starts.</param>
    public RenderedReport Produce(ReportInput input, ParsimonyQuerySession session, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(session);
        if (!cancellation.CanBeCanceled) return ProduceCore(input, session, cancellation);
        var registration = session.BeginPage(cancellation);
        try
        {
            return ProduceCore(input, session, cancellation);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation);
        }
        finally
        {
            session.EndPage(registration);
        }
    }

    private static RenderedReport ProduceCore(ReportInput input, ParsimonyQuerySession session,
        CancellationToken cancellation)
    {
        if (input is not ReportInput.Parsimony parsimony)
            throw new ReportRefusalException(KindName,
                "A Parsimony report needs a frozen Baseline evidence bundle, not an Assessment input.");
        var joinQuality = session.ReadJoinQuality(parsimony.Inputs.EvidenceScope);
        var result = MeasureRunner.ExecuteCore(parsimony.MeasureId, session, parsimony.Inputs.BundleId, cancellation);
        var findings = result.Findings;
        var dispositions = ParsimonyDispositionQuery.Project(session, findings, reportId: null);
        var familyDescriptions = result.FamilyDescriptions ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var text = new System.Text.StringBuilder();
        text.AppendLine("Parsimony advisory report");
        text.AppendLine($"{(parsimony.Inputs.InputKind == "candidate" ? "Candidate" : "Baseline")} bundle: " +
            parsimony.Inputs.BundleId);
        text.AppendLine($"Evidence scope: {joinQuality.Scope}" +
            (joinQuality.ScopeAvailable ? string.Empty : " (unavailable)"));
        text.AppendLine($"Project denominators: {joinQuality.ProjectWordforms} wordforms, " +
            $"{joinQuality.ProjectApprovedReadings} Approved readings, " +
            $"{joinQuality.ProjectDisapprovedReadings} Disapproved readings, " +
            $"{joinQuality.ProjectTextOccurrences} Text occurrences.");
        if (joinQuality.ScopeAvailable)
        {
            text.AppendLine($"Scope denominators: {joinQuality.ScopeForms} forms, " +
                $"{joinQuality.ScopeWordforms} wordforms, {joinQuality.ScopeApprovedReadings} Approved readings, " +
                $"{joinQuality.ScopeLexemes} lexemes" +
                (joinQuality.ScopeTextOccurrences is { } occurrences ? $", {occurrences} Text occurrences." : "."));
        }
        // A check that looked and found nothing says nothing; a check that could not look says so as a note.
        var note = ParsimonyNotes.NotChecked(result);
        if (note is not null)
            text.AppendLine(note.Text);
        // Authored gates the compiler ignored are information only: they never count, rank or take a disposition.
        var noEffect = session.ReadNoEffectNotes();
        foreach (var item in noEffect)
            text.AppendLine(item.Text);
        var notes = new List<ParsimonyNote>();
        if (note is not null) notes.Add(note);
        notes.AddRange(noEffect);
        // A note replaces the status line unless the measure computed findings, whose count is still shown.
        var showStatus = note is null
            ? result.Run.Status != ParsimonyMeasureStatus.Computed || result.Run.FindingItems != 0
            : result.Run.Status == ParsimonyMeasureStatus.Computed && result.Run.FindingItems != 0;
        if (showStatus)
        {
            text.AppendLine($"{parsimony.MeasureId}: {result.Run.Status}; " +
                (result.Run.Number is { } number
                    ? $"{number.Numerator}/{number.Denominator} {number.Unit}."
                    : result.Run.Detail ?? "Required facts are unavailable."));
            if (result.Run.Detail is not null && result.Run.Number is not null)
                text.AppendLine($"  Detail: {result.Run.Detail}");
        }
        AppendPresentation(text, dispositions,
            finding => Caption(session, finding, familyDescriptions),
            finding => finding.EvidenceObjects.Select(item => item.ObjectGuid)
                .OfType<string>().Select(session.DescribeObject).OfType<string>().ToArray());
        return new RenderedReport(KindName, text.ToString())
        {
            ParsimonyFindings = [.. findings.Select(finding => finding with
            {
                ItemNames = ItemNamesFor(finding, session.DescribeObject),
                Description = DescribeFinding(session, finding),
            })],
            ParsimonyMeasureRuns = [result.Run],
            ParsimonyJoinQuality = joinQuality,
            ParsimonyDispositionProjection = dispositions,
            ParsimonyNotes = notes,
        };
    }

    internal static void AppendPresentation(
        System.Text.StringBuilder text,
        ParsimonyDispositionProjection dispositions,
        Func<ParsimonyFinding, string> caption,
        Func<ParsimonyFinding, IEnumerable<string>> describeItems)
    {
        if (dispositions.ActiveCount + dispositions.SuppressedCount + dispositions.AgentSuppressedCount +
            dispositions.ResurfacedCount + dispositions.UnresolvedJudgmentCount > 0)
            text.AppendLine($"Presentation: {dispositions.ActiveCount} Active, " +
                $"{dispositions.SuppressedCount} set aside by a person, " +
                $"{dispositions.AgentSuppressedCount} set aside by an agent, " +
                $"{dispositions.ResurfacedCount} resurfaced, " +
                $"{dispositions.UnresolvedJudgmentCount} unresolved judgment(s).");
        foreach (var row in dispositions.Unresolved.Where(item => item.Check != "capability"))
            text.AppendLine(ParsimonyJudgmentText.Line(row));
        foreach (var presentation in dispositions.Findings.Where(item => item.State is "active" or "resurfaced"))
        {
            var finding = presentation.Finding;
            text.AppendLine($"  {caption(finding)}: " +
                $"{finding.Number.Numerator}/{finding.Number.Denominator} {finding.Number.Unit}.");
            if (presentation.State == "resurfaced")
            {
                var label = presentation.ActorKind == "human" ? "Ruling" : "Agent Ruling";
                text.AppendLine($"    Previously {presentation.Disposition} ({label}); relevant evidence changed from " +
                    $"{presentation.PreviousEvidenceDigest}.");
                if (presentation.Reason is not null) text.AppendLine($"    Previous reason: {presentation.Reason}");
            }
            var items = describeItems(finding).ToArray();
            if (items.Length > 0)
                text.AppendLine($"    Items: {string.Join(", ", items.Select(item => $"\"{item}\""))}.");
            text.AppendLine($"    Identity: {finding.AttachesTo.Identity}");
            foreach (var limitation in finding.Limitations)
                text.AppendLine($"    Limit: {limitation}");
        }
        AppendSetAsideGroup(text, "Set aside by a person", dispositions.Findings, "suppressed",
            caption, agentRuling: false);
        AppendSetAsideGroup(text, "Set aside by an agent", dispositions.Findings, "agent-suppressed",
            caption, agentRuling: true);
    }

    private static void AppendSetAsideGroup(
        System.Text.StringBuilder text,
        string heading,
        IReadOnlyList<ParsimonyFindingDispositionViewRow> findings,
        string state,
        Func<ParsimonyFinding, string> caption,
        bool agentRuling)
    {
        var group = findings.Where(item => item.State == state).ToArray();
        if (group.Length == 0) return;
        text.AppendLine($"{heading} ({group.Length}):");
        foreach (var row in group)
        {
            var label = agentRuling ? $"Agent Ruling ({row.Disposition})" : row.Disposition;
            text.AppendLine($"  {caption(row.Finding)}: {label}.");
            if (row.Reason is not null) text.AppendLine($"    Reason: {row.Reason}");
        }
    }

    internal static string Caption(ParsimonyQuerySession session, ParsimonyFinding finding,
        IReadOnlyDictionary<string, string> familyDescriptions)
    {
        if (finding.GroupKey is { } groupKey && familyDescriptions.TryGetValue(groupKey, out var description))
            return description;
        return DescribeFinding(session, finding);
    }

    /// <summary>
    /// Names a finding's subject in words: the kind segment that precedes the first identity segment the facts
    /// can describe, then those words, such as <c>environment "unused"</c>. Falls back to the raw identity.
    /// </summary>
    internal static string DescribeFinding(ParsimonyQuerySession session, ParsimonyFinding finding)
    {
        foreach (var (kind, guid) in ParsimonyFindingIdentity.GuidSegments(finding))
        {
            var words = finding.AttachesTo.AuthoredObjectKind == ParsimonyAuthoredObjectKind.InflectionalMsa
                ? session.DescribeMsa(guid)
                : session.DescribeObject(guid);
            if (words is null) continue;
            return kind is not null ? $"{kind} \"{words}\"" : $"\"{words}\"";
        }
        return finding.AttachesTo.Identity;
    }

    /// <summary>
    /// The names of the items a finding concerns, as the facts name them. An item the facts cannot name is left out rather
    /// than shown by its identity, so an empty list means the Report names none.
    /// </summary>
    internal static IReadOnlyList<string> ItemNamesFor(ParsimonyFinding finding, Func<string, string?> describeObject)
    {
        var names = finding.EvidenceObjects.Select(item => item.ObjectGuid).OfType<string>()
            .Select(describeObject).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0 && Guid.TryParse(finding.AttachesTo.Identity, out _) &&
            describeObject(finding.AttachesTo.Identity) is { } attached)
            names.Add(attached);
        return names;
    }
}
