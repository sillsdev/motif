using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Model;
using SIL.Motif.Commands.Store;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Runner.Operations;
using SIL.LCModel;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Worker.Baselines;
using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Requires the newest Trial's current green gate for Autonomous Apply (ADR 0017 and ADR 0021).</summary>
internal static class AutonomousTrialGate
{
    // Proposals that can lose no word, such as Guide-only or HC-setting-only ones: no Trial gates them.
    internal static bool ExemptProposal(ProjectLocator project, ProposalRecord proposal, LcmCache? live = null,
        Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null) =>
        proposal.ProposalJson is { } json &&
        ExemptOperations(project, ProposalJsonParser.Parse(json).Operations, live, gdrSummaries);

    /// <summary>
    /// The operations that only register or edit a Source (Motif's own "Motif Sources" list): they reach neither the grammar,
    /// the lexicon nor a parse. A Source's Occurrence approvals are analysis changes, not these, so they stay gated.
    /// </summary>
    internal static readonly IReadOnlySet<string> ParseNeutralSourceKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        ScriptureSourceOperationKinds.Create, ScriptureSourceOperationKinds.SetName, ScriptureSourceOperationKinds.SetContext,
        ScriptureSourceOperationKinds.SetVersification, ScriptureSourceOperationKinds.SetStatus,
        ScriptureSourceOperationKinds.SetPath,
    };

    /// <summary>
    /// Operations touching only parse-neutral metadata, glosses, bibliography tags, or display-only
    /// inflection class labels (all <c>Inert</c> in <c>MarkRules</c>). Needs no Trial when unmixed.
    /// </summary>
    internal static readonly IReadOnlySet<string> ParseNeutralMetadataKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        AttributionOperationKinds.AppendToBibliography,
        CatalogSourceIdOperationKinds.Set, CatalogSourceIdOperationKinds.Clear,
        LexicalSenseOperationKinds.SetGloss, LexicalSenseOperationKinds.ClearGloss,
        MoInflClassNameOperationKinds.SetName, MoInflClassNameOperationKinds.ClearName,
        MoInflClassAbbreviationOperationKinds.SetAbbreviation, MoInflClassAbbreviationOperationKinds.ClearAbbreviation,
    };

    private static bool IsInflClassDescription(OperationEnvelope operation) =>
        operation.Kind == TextRichStringOperationKinds.Set &&
        operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("field", out var field) && field.ValueKind == JsonValueKind.String &&
        field.GetString() == "MoInflClass.Description";

    private static bool IsExemptMetadataOperation(OperationEnvelope operation) =>
        ParseNeutralSourceKinds.Contains(operation.Kind) ||
        ParseNeutralMetadataKinds.Contains(operation.Kind) ||
        IsInflClassDescription(operation);

    /// <summary>True when these operations are exempt from the Trial gate without reading the project.</summary>
    internal static bool IsExemptWithoutProject(IReadOnlyList<OperationEnvelope> operations) =>
        (operations.Count > 0 && operations.All(IsExemptMetadataOperation)) ||
        ActiveParserOnlyProposal.Matches(operations);

    /// <summary>True when deciding whether these operations are exempt from the Trial gate requires reading the project.</summary>
    internal static bool NeedsProjectReadForExemption(IReadOnlyList<OperationEnvelope> operations) =>
        !IsExemptWithoutProject(operations) &&
        (WritingSystemAddOnlyReadiness.OnlyAddsWritingSystems(operations) ||
         (operations.Any(operation => operation.Kind == EditTextNotesOperationKinds.Set || operation.Target is not null) &&
          operations.All(GuideNotesOnlyProposal.MayBeExempt)));

    internal static bool ExemptOperations(ProjectLocator project, IReadOnlyList<OperationEnvelope> operations,
        LcmCache? live = null, Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null)
    {
        if (IsExemptWithoutProject(operations)) return true;
        if (WritingSystemAddOnlyReadiness.OnlyAddsWritingSystems(operations))
            return WritingSystemAddOnlyReadiness.LandsAfterAnExistingVernacular(project, live);
        if (operations.All(operation => operation.Kind != EditTextNotesOperationKinds.Set) &&
            operations.All(operation => operation.Target is null)) return false;
        static HashSet<string> ToSectionSet(IReadOnlyList<GdrSummary> items) => items
            .Select(item => SIL.Motif.Runner.Operations.OperationSlotRegistry.ByGuid(SIL.Motif.Contract.Ids.CanonicalId.Parse(item.Id)).Value)
            .ToHashSet(StringComparer.Ordinal);
        var sections = gdrSummaries is not null
            ? ToSectionSet(gdrSummaries.Value)
            : live is not null
                ? ToSectionSet(GdrReader.List(live))
                : ProjectReadCache.ReadSaved(project, (_, cache) => ToSectionSet(GdrReader.List(cache)));
        // A section the Proposal creates is a Guide section for its own later edits.
        foreach (var created in operations.Where(operation => operation.Kind == GdrSectionOperationKinds.Create && operation.EntityId is not null))
            sections.Add(SIL.Motif.Runner.Operations.OperationSlotRegistry.ByGuid(created.EntityId!.Value).Value);
        return GuideNotesOnlyProposal.ExemptionFor(operations, sections) is not null;
    }

    /// <summary>Adds to a gate refusal of an Apply that asked for no Trial that asking does not lift the gate.</summary>
    internal static Refusal ExplainNoTrial(Refusal refusal, Actor actor) => refusal.Code != RefusalCodes.ApplyTrialGate
        ? refusal
        : new Refusal(refusal.Code, refusal.Reason, refusal.Message +
            " --no-trial only chooses which Dry Run is applied; it does not lift this gate" +
            (actor.IsAgent ? " for an agent." : "."), refusal.Facts, refusal.ParserDiagnostic);

    private const int HeldWordsShown = 10;

    /// <summary>What a gate stopped an Apply for.</summary>
    /// <param name="Reason">The refusal's reason, without what a person is told to do about it.</param>
    /// <param name="Holds">The Trial's holds; empty when the gate could not judge the Trial.</param>
    /// <param name="Unmeasured">The Trial was killed, interrupted or left cases unmeasured, so no one can force past it.</param>
    internal sealed record GateStop(string Reason, IReadOnlyList<TrialHold> Holds, bool Unmeasured)
    {
        /// <summary>The refusal code the stop carries.</summary>
        public string Code { get; } = RefusalCodes.ApplyTrialGate;
    }

    // A word that stopped at a limit was measured, so the stopped holds are not among these.
    private static bool LeavesUnmeasured(TrialHoldKind kind) => kind is TrialHoldKind.NoBaselineParse or
        TrialHoldKind.MaxWords or TrialHoldKind.NoMeasuredWords or TrialHoldKind.NotMeasuredCases or
        TrialHoldKind.RunInterrupted;

    private const string UnmeasuredCannotBeForced =
        "A Trial that was killed or interrupted, or left required cases unmeasured, cannot be forced; " +
        "a word stopped at a limit counts as measured and can be forced.";

    /// <summary>How to wait for a Trial that has not ended, without cancelling it when the wait does.</summary>
    internal static string WaitAdvice(string fwdata, string jobId) => "Wait for it with `motif jobs wait " + jobId +
        " --project " + Queries.TrialAdvice.ProjectArg(fwdata) + " --wait-timeout-ms <ms>`, then apply again.";

    // What a person is told: what is held, then both ways on and what --force does not cover.
    private static string PersonMessage(ProjectLocator project, string id, string reason, IReadOnlyList<TrialHold>? holds,
        bool unmeasured, string? waitFor)
    {
        var projectArg = Queries.TrialAdvice.ProjectArg(project.FullFwDataPath);
        var held = holds is { Count: > 0 }
            ? "Held: " + string.Join("; ", holds.Select(hold => Describe(hold))) + "."
            : reason;
        var options = (holds ?? []).Select(hold => hold.Waiver).OfType<string>().Distinct(StringComparer.Ordinal)
            .Select(option => option + (option == "--expect-work" ? " <reason>" : " <file>")).ToArray();
        var first = options.Length > 0
            ? "declare what is intended with `motif proposal trial --project " + projectArg + " " + id +
              " --refresh-report " + string.Join(" ", options) + "` (or change the Proposal and run a fresh Trial)"
            : holds is { Count: > 0 }
                ? "put it right (" + string.Join(" ", holds.Select(hold => hold.Remedy).Distinct(StringComparer.Ordinal)) + ")"
                : "put that right and apply again";
        var start = "Proposal " + id + " is held by this project's gate, so nothing was applied. " + held;
        if (waitFor is not null)
            return start + " " + waitFor + " --force does not pass this. " + UnmeasuredCannotBeForced;
        if (unmeasured)
            return start + " Run a complete Trial (`" + Queries.TrialAdvice.Command(project.FullFwDataPath, id) +
                "`), then apply again. --force does not pass this. " + UnmeasuredCannotBeForced;
        return start + " Either " + first + ", or apply it anyway with `motif apply --proposal " + id + " --project " +
            projectArg + " --force`, which the Receipt records. --force does not cover removing an object the Dry Run " +
            "did not list, a missing Dry Run, a Trial limited by --max-words, or a Correction no person has recorded. " +
            UnmeasuredCannotBeForced;
    }

    /// <summary>One hold in plain words: its count, what it is, and as many of its first words as fit in <paramref name="limit"/>.</summary>
    internal static string Describe(TrialHold hold, int limit = int.MaxValue)
    {
        var what = hold.Kind switch
        {
            TrialHoldKind.LostWords => "word(s) would lose their analysis or a confirmed reading",
            TrialHoldKind.UnnamedLostWords => "word(s) would lose their analysis, not named by this report",
            TrialHoldKind.NoCorpusWords => "no corpus words to measure",
            TrialHoldKind.NoBaselineParse => "word(s) have no Baseline parse",
            TrialHoldKind.MaxWords => "word(s) were left out by --max-words",
            TrialHoldKind.NoMeasuredWords => "no words were measured",
            TrialHoldKind.NotMeasuredCases => "case(s) were not measured",
            TrialHoldKind.RunInterrupted => "interruption(s) left the measurement incomplete",
            TrialHoldKind.ChangedCanaryWords => "canary word(s) changed",
            TrialHoldKind.StoppedWords => "word(s) were stopped before they finished",
            TrialHoldKind.StoppedCases => "case(s) were stopped before they finished",
            TrialHoldKind.UncomparableCanaryWords => "canary word(s) could not be compared",
            TrialHoldKind.HeldWords => "approved word(s) gain a second reading",
            TrialHoldKind.DoubledWords => "word(s) gain a second reading",
            TrialHoldKind.UnidentifiedReading => "reading(s) could not be identified",
            TrialHoldKind.GatePolicy => "gate policy finding(s)",
            TrialHoldKind.UnjudgedOpenWords => "word(s) without a reading were not judged",
            TrialHoldKind.OpenWords => "approved or gold word(s) have no reading",
            TrialHoldKind.ParserWork => "rise in parser work above the limit",
            TrialHoldKind.DroppedGrammar => "finding(s) of grammar the parser dropped",
            TrialHoldKind.UncheckedGrammar => "dropped grammar was not checked",
            TrialHoldKind.LostGoldReadings => "gold word(s) lose a reading",
            _ => "other hold(s)",
        };
        var words = hold.Words.Take(HeldWordsShown).ToList();
        string Text()
        {
            var text = (hold.Count > 0 ? hold.Count + " " : "") + what;
            if (hold.Words.Count == 0) return text;
            var more = hold.Count - words.Count;
            return words.Count == 0 ? text + ": " + more + " too long to list here"
                : text + ": " + string.Join(", ", words) + (more > 0 ? " and " + more + " more" : "");
        }
        // Words are dropped whole and counted, so a bound never cuts the list in silence.
        while (words.Count > 0 && Text().Length > limit) words.RemoveAt(words.Count - 1);
        return Text();
    }

    /// <summary>Whether the loaded live project still has the semantic state a Baseline recorded.</summary>
    internal static bool LiveMatchesBaseline(LcmCache live, SIL.Motif.Contract.Baselines.BaselineToken baseline) =>
        baseline.ProjectionVersion == BaselineSemanticDigest.ProjectionVersion &&
        baseline.ProjectIdentity == live.LangProject.Guid.ToString("D") &&
        LoadedProjectDigest.Matches(live, baseline);

    private static string NotCurrentReason(TrialJobListing job, bool proposalEdited, Freshness freshness)
    {
        var reasons = new List<string>();
        if (proposalEdited || freshness.Reasons.Contains("proposal-changed"))
            reasons.Add("the Proposal changed since the Trial");
        if (freshness.Reasons.Contains("baseline-changed"))
            reasons.Add("the project's grammar changed since the Trial measured it");
        if (freshness.Reasons.Contains("newer-trial")) reasons.Add("a newer gating Trial of this Proposal exists");
        if (freshness.Reasons.Contains("prerequisite-changed") || freshness.Reasons.Contains("prerequisite-unavailable"))
            reasons.Add("a prerequisite Proposal changed");
        if (freshness.Reasons.Contains("parser-changed")) reasons.Add("the parser changed since the Trial");
        if (freshness.Reasons.Contains("parser-unavailable"))
            reasons.Add("parser-unavailable: " + (freshness.Detail ?? "no launchable parser was found"));
        return reasons.Count == 0
            ? $"The newest gating Trial {job.JobId} has no verifiable current identity."
            : $"The newest gating Trial {job.JobId} is not current: " + string.Join("; ", reasons) + ".";
    }

    /// <summary>The keys of the words a declaration excused: NFD, as the gate's expected losses are keyed, whatever spelling the report wrote.</summary>
    internal static HashSet<string> ExcusedKeys(IEnumerable<string> excused) => excused.Select(WordTypeKey.Of).ToHashSet(StringComparer.Ordinal);

    private static TrialGateWaiver WaiverOf(ReportView report, TrialGate gate)
    {
        var declarations = report.LossDeclarations;
        var after = ExcusedKeys(declarations?.AfterTrialExcused ?? []);
        var lines = declarations?.AfterTrial.Select(line => line.Split('\t', 2)).Select(parts => (Word: WordTypeKey.Of(parts[0]), Parts: parts)).ToArray() ?? [];
        var losses = gate.ExpectedLosses.Order(StringComparer.Ordinal).Select(word =>
        {
            var key = WordTypeKey.Of(word);
            var afterTrial = after.Contains(key);
            return new WaivedLoss(word, afterTrial ? "after-trial" : "start-time", afterTrial ? declarations!.DeclaredUtc : null,
                afterTrial ? lines.Where(line => line.Word == key && line.Parts.Length > 1).Select(line => line.Parts[1]).Order(StringComparer.Ordinal).ToArray() : [],
                (report.Losses?.NewlyLostReadings ?? []).Where(row => row.Signature is not null &&
                    WordTypeKey.Of(row.Word) == key).Select(row => row.ReadingIdentity)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        }).ToArray();
        var goldDoubled = (report.HeldWaivedWords ?? []).Order(StringComparer.Ordinal).ToArray();
        var capped = (report.ExpectedCappedWords ?? []).Order(StringComparer.Ordinal).ToArray();
        var open = (report.OpenWaivedWords ?? []).Order(StringComparer.Ordinal).ToArray();
        var lostReadings = (report.Losses?.LostGoldReadings ?? []).Where(group => group.Reason is not null).ToArray();
        return new TrialGateWaiver(report.ReportId, report.ReportDigest, losses, goldDoubled,
            DeclaredSetsDigest(report.ReportDigest, losses, goldDoubled, capped, report.LaterDeclarations, open, report.ExpectedWorkReason,
                lostReadings),
            capped.Length == 0 ? null : capped, report.LaterDeclarations, open.Length == 0 ? null : open, report.ExpectedWorkReason,
            lostReadings.Length == 0 ? null : lostReadings);
    }

    /// <summary>A digest over the judged report and every declared set, so Apply's echo and its Receipt can be checked against the Trial.</summary>
    internal static string DeclaredSetsDigest(string reportDigest, IReadOnlyList<WaivedLoss> losses, IReadOnlyList<string> goldDoubled,
        IReadOnlyList<string>? expectedCapped = null, IReadOnlyList<TrialLaterDeclaration>? later = null,
        IReadOnlyList<string>? expectedOpen = null, string? expectedWork = null,
        IReadOnlyList<TrialLostCause>? lostReadings = null)
    {
        var text = new System.Text.StringBuilder(reportDigest).Append('\n');
        foreach (var loss in losses.OrderBy(item => item.Word, StringComparer.Ordinal))
            text.Append("loss\t").Append(loss.Word).Append('\t').Append(loss.Source).Append('\t')
                .Append(string.Join(',', loss.AnalysisIds.Order(StringComparer.Ordinal))).Append('\n');
        foreach (var row in goldDoubled.Order(StringComparer.Ordinal)) text.Append("gold-doubled\t").Append(row).Append('\n');
        foreach (var word in (expectedCapped ?? []).Order(StringComparer.Ordinal)) text.Append("expected-capped\t").Append(word).Append('\n');
        foreach (var row in (expectedOpen ?? []).Order(StringComparer.Ordinal)) text.Append("open\t").Append(row).Append('\n');
        if (expectedWork is not null) text.Append("expected-work\t").Append(expectedWork).Append('\n');
        foreach (var group in lostReadings ?? [])
            text.Append("lost-reading\t").Append(group.Cause).Append('\t').Append(group.WordCount).Append('\t').Append(group.Reason)
                .Append('\n');
        foreach (var item in later ?? [])
            text.Append("later\t").Append(item.Kind).Append('\t').Append(item.DeclaredBy).Append('\t').Append(item.DeclaredUtc)
                .Append('\t').Append(string.Join('\n', item.Lines)).Append('\n');
        return "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>The echo an Apply result carries for a waiver, or null when the Trial declared nothing.</summary>
    internal static DeclaredSetsEcho? EchoOf(TrialGateWaiver? waiver) => waiver is null ? null :
        new(waiver.ReportId, waiver.ReportDigest, waiver.Losses.Select(loss => loss.Word).ToArray(),
            waiver.GoldDoubled ?? [], waiver.ExpectedCapped ?? [],
            waiver.DeclaredSetsDigest ?? DeclaredSetsDigest(waiver.ReportDigest, waiver.Losses, waiver.GoldDoubled ?? [], waiver.ExpectedCapped,
                waiver.LaterDeclarations, waiver.ExpectedOpen, waiver.ExpectedWork, waiver.LostReadings),
            waiver.LaterDeclarations, waiver.ExpectedOpen, waiver.ExpectedWork, waiver.LostReadings);

    /// <summary>
    /// Why Autonomous Apply may not proceed, or null when the newest Trial's gate is green. <paramref name="waived"/> lists
    /// the lost words that a declared expected loss excused and the report they were judged in, for the Apply to record.
    /// </summary>
    internal static Refusal? Check(MotifDatabase database, ProjectLocator project, ProposalRecord proposal,
        out TrialGateWaiver? waived, LcmCache? live = null, bool forPerson = false, Action<GateStop>? onStop = null,
        ProjectConfiguration? configuration = null, bool? exempt = null,
        IReadOnlyList<TrialJobListing>? trialListings = null, Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null) =>
        Check(database, project, proposal, out waived, out _, live, forPerson, onStop,
            configuration, exempt, trialListings, gdrSummaries);

    /// <summary>
    /// Same check as the shorter overload, also returning the exact Trial job id and gate verdict that
    /// admitted the Apply so the Receipt records that Trial.
    /// </summary>
    internal static Refusal? Check(MotifDatabase database, ProjectLocator project, ProposalRecord proposal,
        out TrialGateWaiver? waived, out (string JobId, string Gate)? checkedTrial, LcmCache? live = null,
        bool forPerson = false, Action<GateStop>? onStop = null, ProjectConfiguration? configuration = null,
        bool? exempt = null, IReadOnlyList<TrialJobListing>? trialListings = null,
        Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null)
    {
        waived = null;
        checkedTrial = null;
        var key = ProjectWorkspaceKey.Compute(project);
        string? jobId = null, declaredSets = null;
        var unmeasured = false;
        string? waitFor = null;
        Refusal Refuse(string reason, bool remedyGiven = false, IReadOnlyList<TrialHold>? holds = null)
        {
            onStop?.Invoke(new GateStop(reason, holds ?? [], unmeasured));
            return new Refusal(
            RefusalCodes.ApplyTrialGate, FailureReason.Refused,
            forPerson ? PersonMessage(project, proposal.ProposalId.Value, reason, holds, unmeasured, waitFor) :
            "Autonomous Apply requires the newest gating Trial of this Proposal revision and project state to have a green gate. " +
            reason + (declaredSets is null ? "" : " The Trial gated declared sets " + declaredSets + ".") +
            (remedyGiven ? "" :
                " Review the Trial's named losses, held second readings, stopped words, words without a reading and any rise in parser work. If each is intended, declare it with " +
                "'proposal trial --refresh-report [--expect-loss <file>] [--expect-gold-doubled <file>] [--expect-capped <file>] [--expect-open <file>] [--expect-work <reason>] [--expect-lost-reading <file>]', " +
                "which rebuilds the gate from the retained evidence without a new parse and excuses only what is named. " +
                "Otherwise change the Proposal and run a fresh Trial."),
            new Dictionary<string, string> { ["proposalId"] = proposal.ProposalId.Value, ["jobId"] = jobId ?? "" });
        }
        try
        {
            if (exempt ?? ExemptProposal(project, proposal, live, gdrSummaries)) return null;
            configuration ??= new ProjectConfigurationReader().Read(project);
            if (configuration.GateWordSets is null)
            {
                var existing = configuration.ReviewWordSets.FirstOrDefault();
                var declaration = "[gate]\nword-sets = [\"" + (existing?.Id ?? "gold") + "\"]";
                if (existing is null)
                    declaration += "\n\n[[review-word-set]]\nid = \"gold\"\nname = \"Gold words\"\nrole = \"regression\"\nselection = \"Gold words\"";
                return new Refusal(RefusalCodes.ApplyGateUndeclared, FailureReason.Refused,
                    "Autonomous Apply requires a declared gate: the [gate] word-sets key in " + ProjectConfigurationReader.PathFor(project) +
                    " names the Gold Selection (a review word set) that every Apply is measured against. Add this TOML:\n" + declaration +
                    "\nSave the Selection named in selection = \"...\" (or use manifest = \"gold.jsonl\" for a JSONL word-set file), " +
                    "then run a fresh Trial. The gate reuses [gain-gate] and [parsimony] block-on. See 'motif help config show', " +
                    "section \"Declare an Autonomous Apply gate\".");
            }
            var listings = trialListings ?? Trials.OrderedListingsFor(database, key);
            var gateJob = Trials.SelectGateJob(listings, proposal.ProposalId.Value);
            if (gateJob is null &&
                Trials.SelectJob(listings, proposal.ProposalId.Value) is { } workingSet)
            {
                jobId = workingSet.JobId;
                return Refuse("This Proposal has only working-set Trials, which measured a chosen word list, so none can " +
                    "authorize Apply. Run a Trial (`motif trial <id>`).");
            }
            if (gateJob is { } job)
            {
                jobId = job.JobId;
                unmeasured = job.Status != JobStatus.Completed;
                if (unmeasured)
                {
                    var status = "The newest Trial is " + JobStatusJson.ToWire(job.Status) + ".";
                    if (job.Status is not (JobStatus.Queued or JobStatus.Running)) return Refuse(status);
                    waitFor = WaitAdvice(project.FullFwDataPath, job.JobId);
                    return Refuse(status + " " + waitFor, remedyGiven: true);
                }
                var read = Host.CostTally.Time("trial-review-read", () =>
                    new TrialReviewCommands(database).ReadForGate(
                        new ReviewReadRequest(key, proposal.ProposalId.Value, JobId: job.JobId), listings));
                if (!read.Succeeded || read.Value is not AvailableTrialResult { Gate: { } gate } available)
                    return Refuse("The newest Trial has no retained gate verdict; older evidence cannot authorize this Apply.");
                declaredSets = available.Report.DeclaredGate?.DeclaredSets.Summary();
                // Read before the freshness checks, so a stale Trial that measured too little cannot be forced either.
                unmeasured = gate.Holds?.Any(hold => LeavesUnmeasured(hold.Kind)) == true;
                // An unreadable parser is left to freshness below, whose refusal says which path failed.
                if (!available.Report.Freshness.Reasons.Contains("parser-unavailable") &&
                    TrialBuildCheck.RefuseJob(database, project.FullFwDataPath, proposal.ProposalId.Value, job.JobId) is { } differs)
                {
                    onStop?.Invoke(new GateStop(differs.Message, gate.Holds ?? [], unmeasured));
                    return differs;
                }
                if (available.Report.Pins.IntentDigest != proposal.IntentDigest ||
                    available.Report.Freshness.Relation != FreshnessRelation.Current)
                    return Refuse(NotCurrentReason(job, available.Report.Pins.IntentDigest != proposal.IntentDigest,
                        available.Report.Freshness));
                if (available.Report.DeclaredGate is not { } declaration ||
                    !DeclaredTrialGatePolicy.Current(database, project, configuration, declaration))
                    return Refuse("The Trial did not capture the current declared gate scope and policy.");
                if (live is not null)
                {
                    var baseline = available.Report.Pins.BaselineToken;
                    var input = TrialJobInput.Parse(new JobRepository(database).GetWithoutDryRun(job.JobId)!.InputJson);
                    var captured = input.ReviewInputs is { } reference ? ReviewInputArtifacts.Read(database, reference) : null;
                    if (!Host.CostTally.Time("live-matches-baseline", () => LiveMatchesBaseline(live, baseline)) ||
                        captured?.Baseline != baseline || captured.BaselineSidecarDigest is not { } measuredSidecars ||
                        ProgressSourceIdentity.CaptureSidecars(project.FullFwDataPath) is not { } liveSidecars ||
                        measuredSidecars != liveSidecars.Digest)
                        return Refuse("The loaded live project's semantic state or writing-system files differ from the Trial Baseline.");
                }
                if (gate.State == TrialGateState.Green && (gate.ExpectedLosses.Count > 0 || available.Report.HeldWaivedWords is { Count: > 0 } || available.Report.OpenWaivedWords is { Count: > 0 } || available.Report.ExpectedCappedWords is { Count: > 0 } ||
                    available.Report.ExpectedWorkReason is not null ||
                    available.Report.Losses?.LostGoldReadings?.Any(group => group.Reason is not null) == true ||
                    available.Report.LaterDeclarations is { Count: > 0 })) waived = WaiverOf(available.Report, gate);
                if (gate.State != TrialGateState.Green)
                    return Refuse("The newest Trial's gate is " + gate.State.Name() + ": " + (gate.Reason ?? "Read the Trial report."),
                        TrialGateEvaluation.ReasonGivesItsRemedy(gate), gate.Holds);
                checkedTrial = (job.JobId, gate.State.Name());
                return null;
            }
            return Refuse("No Trial exists for this Proposal. Run: " + Queries.TrialAdvice.Command(project.FullFwDataPath, proposal.ProposalId.Value) + ".");
        }
        catch (Exception exception) when (exception is JsonException or ContractParseException or InvalidDataException or
            InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or IOException or UnauthorizedAccessException or ProjectConfigurationException)
        {
            return Refuse("The retained Trial evidence could not be read: " + exception.Message);
        }
    }
}
