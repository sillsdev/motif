using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>What staging a pattern decided.</summary>
internal sealed record StagedGuidePattern(string Id, string Section, string Abbreviation, IReadOnlyList<GuidePatternFormStaged> Forms,
    string Stamp, string DraftName, int Operations);

/// <summary>What staging the retirement of a pattern decided.</summary>
internal sealed record StagedGuidePatternRetirement(string Pattern, string DraftName, int Operations);

/// <summary>What staging the approval of a pattern decided.</summary>
internal sealed record StagedGuidePatternApproval(string Pattern, string DraftName, int Operations);

/// <summary>What staging a reaffirm decided.</summary>
internal sealed record StagedGuideReaffirm(IReadOnlyList<GuideReaffirmedPattern> Patterns, int Total, string DraftName, int Operations);

public static partial class ProposalCommands
{
    private const string PatternDiscussionField = "CmPossibility.Discussion";

    /// <summary>
    /// Stages one <c>guide/pattern/create</c> in one Draft save. The step reads the project as the Draft will leave it, so a section
    /// staged just before counts, and every refusal is raised before anything is saved.
    /// </summary>
    internal static CommandOutcome<StagedGuidePattern> StageGuidePattern(GuidePatternAddRequest request, string? namedDraft, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StagedGuidePattern? staged = null;
        var projectName = Path.GetFileNameWithoutExtension(request.ProjectPath);
        var outcome = ProjectStoreCommand.Run(request.ProjectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var steps = new List<ComposeStep>
                {
                    new(null, "AddGuidePattern", (cache, _) =>
                    {
                        ResolveGuideCitation(cache, [request.Section], actor.IsAgent);
                        var section = GdrSectionLookup.FindSection(cache, request.Section) ??
                            throw new GuidePatternRefusal(RefusalCodes.GdrNotFound, FailureReason.NotFound, $"No Grammar Guide section is named '{request.Section}'.");
                        var morphemes = request.Forms.Select(form => PatternMorphemes(cache, form)).ToList();
                        for (var at = 0; at < morphemes.Count; at++)
                            if (morphemes.Take(at).Any(earlier => earlier.Select(m => m.Guid).SequenceEqual(morphemes[at].Select(m => m.Guid))))
                                throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument,
                                    $"Form '{request.Forms[at]}' repeats an earlier form; a pattern's forms differ.");
                        if (morphemes.Count(list => list.Count == 0) > 1)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument,
                                $"At most one form is {GuidePatternBlock.NoneForm}.");
                        var shared = morphemes[0].Select(m => m.Guid).Where(guid => morphemes.All(list => list.Any(m => m.Guid == guid))).ToList();
                        if (shared.Count > 0)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument,
                                $"{CanonicalId.FromGuid(shared[0]).Value} is in every form. A pattern is what differs once the shared morphs are stripped: " +
                                $"leave it out of every form, and write the alternative that is only shared morphs as {GuidePatternBlock.NoneForm}.");
                        var pos = PatternNarrowing<IPartOfSpeech>(cache, request.Pos, "--pos", "a category");
                        var inflClass = PatternNarrowing<IMoInflClass>(cache, request.InflClass, "--infl-class", "an inflection class");
                        var slot = PatternNarrowing<IMoInflAffixSlot>(cache, request.Slot, "--slot", "an affix slot");
                        var now = DateTimeOffset.UtcNow;
                        var stamp = GuideClaimStamp.Of(section);
                        var glossWs = GuideMorphemeStamp.GlossWritingSystems(morphemes.SelectMany(list => list));
                        var block = new GuidePatternBlock(IssueAuthor.From(actor, null).By,
                            actor.IsAgent ? GuidePatternBlock.AgentClass : GuidePatternBlock.PersonClass,
                            new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero),
                            pos?.Guid, inflClass?.Guid, slot?.Guid, stamp,
                            GuideMorphemeStamp.Of(morphemes.SelectMany(list => list), glossWs), glossWs);
                        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
                        var pattern = CanonicalId.Mint();
                        var forms = morphemes.Select(list => (Id: CanonicalId.Mint(), Name: list.Count == 0 ? GuidePatternBlock.NoneForm : string.Join(GuidePatternBlock.FormSeparator, list.Select(PatternLabel)), Morphemes: list)).ToList();
                        var sectionId = CanonicalId.FromGuid(section.Guid);
                        var payload = new
                        {
                            parent = sectionId.Value,
                            name = GuidePatternBlock.NamePrefix + string.Join(" | ", forms.Select(form => form.Name)),
                            ws = analysis,
                            paragraphs = PatternBlockParagraphs(cache, projectName, block, analysis).ToJson(),
                            forms = forms.Select(form => new
                            {
                                entity = form.Id.Value, name = form.Name,
                                paragraphs = PatternFormParagraphs(cache, projectName, form.Morphemes, analysis).ToJson(),
                            }).ToArray(),
                        };
                        staged = new StagedGuidePattern(pattern.Value, sectionId.Value, GdrSectionSupport.NumberOf(cache, section),
                            [.. forms.Select(form => new GuidePatternFormStaged(form.Id.Value, form.Name))], stamp, "", 0);
                        return (JsonSerializer.SerializeToElement(new { target = pattern.Value, section = sectionId.Value }), new[]
                        {
                            new OperationEnvelope(CanonicalId.Mint(), GuidePatternOperationKinds.Create, entityId: pattern,
                                target: CanonicalId.FromGuid(cache.LangProject.Guid), after: JsonSerializer.SerializeToElement(payload)),
                        });
                    }),
                    new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())),
                };
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(request.ProjectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalidFrom(exception, ("draftName", draftName)));
            }
        });
        if (!outcome.Succeeded) return CommandOutcome<StagedGuidePattern>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedGuidePattern>.Success(staged! with
        {
            DraftName = all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName, Operations = all.Sum(item => item.Operations.Count),
        });
    }

    /// <summary>
    /// Stages one <c>guide/pattern/retire</c>: a mark in the pattern's block, so it counts for nothing. An agent may retire only a
    /// pattern it staged itself and never a person's or one a person approved; a person may retire any. The pattern's section is the call's citation.
    /// </summary>
    internal static CommandOutcome<StagedGuidePatternRetirement> StageGuidePatternRetire(string projectPath, string pattern, string? namedDraft, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StagedGuidePatternRetirement? staged = null;
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var steps = new List<ComposeStep>
                {
                    new(null, "RetireGuidePattern", (cache, _) =>
                    {
                        if (!CanonicalId.TryParse(pattern, out var patternId) ||
                            !cache.ServiceLocator.ObjectRepository.TryGetObject(patternId.ToGuid(), out var found) ||
                            found is not ICmPossibility item || !GdrSectionSupport.IsPatternItem(item))
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternNotFound, FailureReason.NotFound,
                                $"'{pattern}' is not a Guide ambiguity pattern. List them with query guide --select id,+patterns.");
                        var section = (ICmPossibility)item.Owner;
                        ResolveGuideCitation(cache, [CanonicalId.FromGuid(section.Guid).Value], actor.IsAgent);
                        var read = GdrPatternReader.Scan(cache).Single(candidate => candidate.Id == item.Guid);
                        if (read.Block?.Retirement is not null)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, $"The pattern {pattern} is already retired.");
                        if (actor.IsAgent && read.Block?.Approval is not null)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternApprovedPersonOnly, FailureReason.Refused,
                                "A person approved this pattern, so only a person retires it. Tell the person which pattern and why it should go; a person retires it from the command line without --autonomous.");
                        if (actor.IsAgent && (read.Block is null || read.Block.Class != GuidePatternBlock.AgentClass || read.Block.By != IssueAuthor.From(actor, null).By))
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternNotYours, FailureReason.Refused,
                                "An agent retires only patterns it staged itself, and never a person's or one it cannot read. Ask the person to retire it, or stage a new pattern.");
                        var now = DateTimeOffset.UtcNow;
                        var at = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
                        staged = new StagedGuidePatternRetirement(CanonicalId.FromGuid(item.Guid).Value, "", 0);
                        return (JsonSerializer.SerializeToElement(new { target = staged.Pattern }), new[]
                        {
                            new OperationEnvelope(CanonicalId.Mint(), GuidePatternOperationKinds.Retire, target: CanonicalId.FromGuid(item.Guid),
                                after: JsonSerializer.SerializeToElement(new { by = IssueAuthor.From(actor, null).By, at = at.ToString(GuidePatternBlock.TimeFormat, System.Globalization.CultureInfo.InvariantCulture), lineEntity = CanonicalId.Mint().Value })),
                        });
                    }),
                    new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())),
                };
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalidFrom(exception, ("draftName", draftName)));
            }
        });
        if (!outcome.Succeeded) return CommandOutcome<StagedGuidePatternRetirement>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedGuidePatternRetirement>.Success(staged! with
        {
            DraftName = all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName, Operations = all.Sum(item => item.Operations.Count),
        });
    }

    /// <summary>
    /// Stages one <c>guide/pattern/approve</c>: a mark in the pattern's block with who and when, which moves it to the person tier.
    /// Only a person approves, so an agent is refused. Approval never changes whether a pattern counts.
    /// </summary>
    internal static CommandOutcome<StagedGuidePatternApproval> StageGuidePatternApprove(string projectPath, string pattern, string? namedDraft, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StagedGuidePatternApproval? staged = null;
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var steps = new List<ComposeStep>
                {
                    new(null, "ApproveGuidePattern", (cache, _) =>
                    {
                        if (!CanonicalId.TryParse(pattern, out var patternId) ||
                            !cache.ServiceLocator.ObjectRepository.TryGetObject(patternId.ToGuid(), out var found) ||
                            found is not ICmPossibility item || !GdrSectionSupport.IsPatternItem(item))
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternNotFound, FailureReason.NotFound,
                                $"'{pattern}' is not a Guide ambiguity pattern. List them with query guide --select id,+patterns.");
                        if (actor.IsAgent)
                            throw new GuidePatternRefusal(RefusalCodes.ComposeApprovePersonOnly, FailureReason.Refused,
                                "Only a person approves an ambiguity pattern. Stage the pattern with guide pattern add; a person approves it from the command line without --autonomous.");
                        var read = GdrPatternReader.Scan(cache).Single(candidate => candidate.Id == item.Guid);
                        if (read.Block is null || read.State is GdrPattern.Unreadable)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, $"The pattern {pattern} cannot be read, so it cannot be approved: {string.Join(" ", read.Problems)}");
                        if (read.Block.Retirement is not null)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, $"The pattern {pattern} is retired; stage a new pattern to approve.");
                        if (read.Block.Approval is not null)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, $"The pattern {pattern} is already approved by {read.Block.Approval.By}.");
                        if (read.State != GdrPattern.Ok)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, $"The pattern {pattern} reads {read.State}, so it counts for nothing: {string.Join(" ", read.Problems)}");
                        var now = DateTimeOffset.UtcNow;
                        var at = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
                        staged = new StagedGuidePatternApproval(CanonicalId.FromGuid(item.Guid).Value, "", 0);
                        return (JsonSerializer.SerializeToElement(new { target = staged.Pattern }), new[]
                        {
                            new OperationEnvelope(CanonicalId.Mint(), GuidePatternOperationKinds.Approve, target: CanonicalId.FromGuid(item.Guid),
                                after: JsonSerializer.SerializeToElement(new { by = IssueAuthor.From(actor, null).By, at = at.ToString(GuidePatternBlock.TimeFormat, System.Globalization.CultureInfo.InvariantCulture), lineEntity = CanonicalId.Mint().Value })),
                        });
                    }),
                    new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())),
                };
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalidFrom(exception, ("draftName", draftName)));
            }
        });
        if (!outcome.Succeeded) return CommandOutcome<StagedGuidePatternApproval>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedGuidePatternApproval>.Success(staged! with
        {
            DraftName = all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName, Operations = all.Sum(item => item.Operations.Count),
        });
    }

    /// <summary>
    /// Stages one <c>guide/pattern/reaffirm</c> per stale pattern in one Draft save (#1459). The step reads the project as the Draft will
    /// leave it, so a claim edit staged just before counts. Without a section it covers the patterns this Draft makes stale (stale after,
    /// not stale in the saved project); with one it covers every stale pattern of that section, which clears staleness that came from
    /// outside Motif. A pattern that is dangling or unreadable is not reaffirmed: a restamp cannot repair a link.
    /// </summary>
    internal static CommandOutcome<StagedGuideReaffirm> StageGuideReaffirm(string projectPath, string reason, string? section, string? namedDraft, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StagedGuideReaffirm? staged = null;
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var inSavedProject = ProjectReadCache.ReadSaved(project, (_, saved) => ApplyStaleLinks.Snapshot(saved));
                var steps = new List<ComposeStep>
                {
                    new(null, "ReaffirmGuidePatterns", (cache, _) =>
                    {
                        ICmPossibility? scope = null;
                        if (section is not null)
                            scope = GdrSectionLookup.FindSection(cache, section) ??
                                throw new GuidePatternRefusal(RefusalCodes.GdrNotFound, FailureReason.NotFound, $"No Grammar Guide section is named '{section}'.");
                        var repository = cache.ServiceLocator.ObjectRepository;
                        var touched = scope is null ? ApplyStaleLinks.Broken(inSavedProject, cache).Select(pattern => pattern.Id).ToHashSet() : null;
                        var targets = GdrPatternReader.Scan(cache).Where(pattern => pattern.State == GdrPattern.Stale && pattern.Block is not null &&
                            (scope is not null ? pattern.Section == scope.Guid : touched!.Contains(pattern.Id))).ToList();
                        if (targets.Count == 0)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternNothingStale, FailureReason.Refused, scope is not null
                                ? $"No ambiguity pattern of section {section} is stale in this Draft's state, so there is nothing to reaffirm."
                                : "This Draft makes no ambiguity pattern stale. Staleness that was already in the project is cleared one section at a time: " +
                                  "guide reaffirm --section <section-id> --reason \"<why>\"; find the sections with query guide --select id,number,pattern-state --where 'pattern-state has stale'.");
                        ResolveGuideCitation(cache, [.. targets.Select(pattern => CanonicalId.FromGuid(pattern.Section).Value).Distinct()], actor.IsAgent);
                        if (actor.IsAgent && targets.Where(pattern => pattern.Block!.Class != GuidePatternBlock.AgentClass || pattern.Block.By != IssueAuthor.From(actor, null).By)
                                .Select(pattern => CanonicalId.FromGuid(pattern.Id).Value).ToList() is { Count: > 0 } notOwn)
                            throw new GuidePatternRefusal(RefusalCodes.GuidePatternNotYours, FailureReason.Refused,
                                $"An agent reaffirms only patterns it staged itself, and never a person's: {string.Join(", ", notOwn.Take(5))}" +
                                (notOwn.Count > 5 ? $" and {notOwn.Count - 5} more" : "") + ". Ask the person to run guide reaffirm from the command line.");
                        var now = DateTimeOffset.UtcNow;
                        var at = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero)
                            .ToString(GuidePatternBlock.TimeFormat, System.Globalization.CultureInfo.InvariantCulture);
                        var listed = new List<GuideReaffirmedPattern>();
                        var operations = new List<OperationEnvelope>();
                        foreach (var pattern in targets)
                        {
                            var owner = (ICmPossibility)repository.GetObject(pattern.Section);
                            var claim = GuideClaimStamp.Of(owner);
                            var analyses = pattern.Forms.SelectMany(form => form.Morphemes).Distinct()
                                .Select(guid => repository.GetObject(guid)).OfType<IMoMorphSynAnalysis>().ToList();
                            var morphemes = GuideMorphemeStamp.Of(analyses, pattern.Block!.GlossWs);
                            var why = (claim != pattern.Block.Stamp, morphemes != pattern.Block.Morphemes) switch
                            {
                                (true, true) => "claim+morphemes", (true, false) => "claim", _ => "morphemes",
                            };
                            if (listed.Count < GuideReaffirmResponse.Shown)
                                listed.Add(new GuideReaffirmedPattern(CanonicalId.FromGuid(pattern.Id).Value, CanonicalId.FromGuid(pattern.Section).Value,
                                    GdrSectionSupport.NumberOf(cache, owner), why));
                            operations.Add(new OperationEnvelope(CanonicalId.Mint(), GuidePatternOperationKinds.Reaffirm, target: CanonicalId.FromGuid(pattern.Id),
                                after: JsonSerializer.SerializeToElement(new { by = IssueAuthor.From(actor, null).By, at, reason, stamp = claim, morphemes, lineEntity = CanonicalId.Mint().Value })));
                        }
                        staged = new StagedGuideReaffirm(listed, targets.Count, "", 0);
                        return (JsonSerializer.SerializeToElement(new { patterns = targets.Count }), operations.ToArray());
                    }),
                    new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())),
                };
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalidFrom(exception, ("draftName", draftName)));
            }
        });
        if (!outcome.Succeeded) return CommandOutcome<StagedGuideReaffirm>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedGuideReaffirm>.Success(staged! with
        {
            DraftName = all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName, Operations = all.Sum(item => item.Operations.Count),
        });
    }

    // The analyses a form names, in order; (none) is the one form with no morpheme.
    private static List<IMoMorphSynAnalysis> PatternMorphemes(LcmCache cache, string form)
    {
        var trimmed = (form ?? "").Trim();
        var found = new List<IMoMorphSynAnalysis>();
        if (trimmed == GuidePatternBlock.NoneForm) return found;
        foreach (var token in trimmed.Split(['+', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var part = token[(token.LastIndexOf('/') + 1)..];
            if (!CanonicalId.TryParse(part, out var id) || !cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var target) ||
                target is not IMoMorphSynAnalysis msa)
                throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument,
                    $"'{token}' in form '{form}' is not the canonical id of a morphological analysis. Read them with: motif query msas --project <fwdata>.");
            found.Add(msa);
        }
        if (found.Count == 0)
            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument,
                $"A form names at least one analysis, or is {GuidePatternBlock.NoneForm}.");
        return found;
    }

    private static T? PatternNarrowing<T>(LcmCache cache, string? id, string flag, string what) where T : class, ICmObject
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!CanonicalId.TryParse(id, out var parsed) || !cache.ServiceLocator.ObjectRepository.TryGetObject(parsed.ToGuid(), out var target) || target is not T typed)
            throw new GuidePatternRefusal(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, $"{flag} '{id}' is not the canonical id of {what}.");
        return typed;
    }

    // The display text of an analysis: its entry's headword and, when the sense that uses it has one, the gloss.
    private static string PatternLabel(IMoMorphSynAnalysis msa)
    {
        var entry = msa.Owner as ILexEntry;
        var head = entry?.HeadWord?.Text is { Length: > 0 } word ? word : CanonicalId.FromGuid(msa.Guid).Value;
        var gloss = entry?.SensesOS.FirstOrDefault(sense => sense.MorphoSyntaxAnalysisRA == msa)?.Gloss.BestAnalysisAlternative.Text;
        return string.IsNullOrEmpty(gloss) || gloss == "***" ? head : $"{head} ({gloss})";
    }

    private static string PatternObjectLabel(ICmObject target)
    {
        try { return target.ShortName is { Length: > 0 } name ? name : CanonicalId.FromGuid(target.Guid).Value; }
        catch (Exception exception) when (exception is InvalidOperationException or NullReferenceException) { return CanonicalId.FromGuid(target.Guid).Value; }
    }

    private static TextParagraphsPayload PatternBlockParagraphs(LcmCache cache, string projectName, GuidePatternBlock block, string analysis)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var lines = block.Lines(guid => PatternObjectLabel(repository.GetObject(guid)));
        var changed = new List<TextParagraphChange>();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var runs = new List<TextRun>();
            var key = new[] { GuidePatternBlock.PosKey, GuidePatternBlock.InflClassKey, GuidePatternBlock.SlotKey }
                .FirstOrDefault(candidate => line.StartsWith(candidate + ": ", StringComparison.Ordinal));
            if (key is not null)
            {
                var guid = key == GuidePatternBlock.PosKey ? block.Pos : key == GuidePatternBlock.InflClassKey ? block.InflClass : block.Slot;
                runs.Add(new TextRun(key + ": ", analysis));
                runs.Add(new TextRun(line[(key.Length + 2)..], analysis, ObjData: GdrReader.ItemLinkData(cache, projectName, repository.GetObject(guid!.Value))));
            }
            else runs.Add(new TextRun(line, analysis));
            changed.Add(new TextParagraphChange(index, null, null, runs));
        }
        return new TextParagraphsPayload(PatternDiscussionField, lines.Select(_ => (string?)null).ToArray(), changed, [],
            new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
    }

    private static TextParagraphsPayload PatternFormParagraphs(LcmCache cache, string projectName, IReadOnlyList<IMoMorphSynAnalysis> morphemes, string analysis)
    {
        var runs = new List<TextRun>();
        if (morphemes.Count == 0) runs.Add(new TextRun(GuidePatternBlock.NoneForm, analysis));
        for (var at = 0; at < morphemes.Count; at++)
        {
            if (at > 0) runs.Add(new TextRun(GuidePatternBlock.FormSeparator, analysis));
            runs.Add(new TextRun(PatternLabel(morphemes[at]), analysis, ObjData: GdrReader.ItemLinkData(cache, projectName, morphemes[at])));
        }
        return new TextParagraphsPayload(PatternDiscussionField, [null], [new TextParagraphChange(0, null, null, runs)], [],
            new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
    }

    private sealed class GuidePatternRefusal(string code, FailureReason reason, string message)
        : ProposalRefusalException(code, reason, message, new Dictionary<string, string>());
}
