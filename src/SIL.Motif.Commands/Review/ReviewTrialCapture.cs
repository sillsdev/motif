using System.Text;
using SIL.Motif.Commands.Affected;
using SIL.LCModel;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Texts;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

internal static class ReviewTrialCapture
{
    internal static CommandOutcome<EnqueueTrialRequest> Capture(EnqueueTrialRequest request,
        IReadOnlyList<string>? ordinaryWords, string? parserPath, Action<IDisposable>? onPinned = null)
    {
        if (request.ReviewInputs is not null) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        // Set only for an all-words Trial whose every Source can be read; only that one covers the corpus.
        var read = request.AllWords && ordinaryWords is null ? AffectedRunner.SourcesOf(request.FwDataPath) : null;
        var corpusSources = read is { Succeeded: true } ? read.Value : null;
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var configuration = new ProjectConfigurationReader().Read(project);
                var wordSetAudit = ReviewWordSetAudit.Scan(project, configuration);
                // Only declared [gate] word-sets belong to a Trial.
                var selected = new HashSet<string>(configuration.GateWordSets ?? [], StringComparer.Ordinal);
                var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project,
                    includeResolvedReadings: false, includeWordContext: false);
                if (!current.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(current.Refusal!);
                var evidence = current.Value!;
                if ((evidence.Baseline is null || evidence.ProjectSummary is null || !File.Exists(evidence.Baseline.FwDataPath)) &&
                    selected.Count == 0)
                    return WithDeclaredOnly(request, ordinaryWords, evidence.Selection?.Selection.Words);
                if (evidence.Baseline is null || evidence.ProjectSummary is null)
                    throw new InvalidOperationException("A published Baseline is required to capture review inputs.");
                using var reader = BaselineReadScope.Open(evidence.Baseline.FwDataPath);
                var cache = reader.Cache;
                var expectations = ReadExpectations(database, cache, request.ProposalId);
                var (identities, assertions, negatives, applied) = expectations;
                var sets = new List<ReviewCaptureSet>();
                var sources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var manifestChecks = new List<(ReviewWordSetManifest Manifest, string Path)>();
                var selectionChecks = new List<(string Name, long Revision)>();
                ReadGateSets(database, project, configuration, evidence.ProjectSummary, expectations, sets, sources,
                    manifestChecks, selectionChecks);
                var limits = request.Limits ?? JobCommands.ResolveTrialLimits(database, project, null, null)?.Limits;
                var scope = configuration.Scopes.FirstOrDefault(item => item.Name == AssessmentScopeConfiguration.DefaultName) ?? configuration.Scopes[0];
                var baseOrdinary = ordinaryWords ?? (corpusSources is not null
                    ? AffectedRunner.CorpusWordsOf(cache, corpusSources).Select(word => word.Form).ToArray()
                    : request.AllWords
                    ? WordQueryResolver.Resolve(WordQueryResolver.AllWordformsQueryText, cache).ToArray()
                    : evidence.Selection?.Selection.Words ?? WordQueryResolver.Resolve(scope.Query, cache).ToArray());
                var baseWords = baseOrdinary.Select(word => word.Normalize(NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);
                var declared = TrialDeclaredWords.Of(request.ExpectedLosses, request.ExpectedGoldDoubled, request.ExpectedCapped, request.ExpectedGain, request.ExpectedOpen,
                    request.ExpectedLostReadings).Select(word => word.Normalize(NormalizationForm.FormD)).ToArray();
                var ordinary = declared.Length > 0 ? [.. TrialDeclaredWords.Merge(baseOrdinary, declared)] : baseOrdinary;
                var declaredOnly = declared.Where(word => !baseWords.Contains(word)).ToHashSet(StringComparer.Ordinal);
                var policyBytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    limits,
                    scope,
                });
                var policyDigest = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(policyBytes));
                IReadOnlyList<string>? selectedIds = selected.Order(StringComparer.Ordinal).ToArray();
                if (request.NegativeWords is { Count: > 0 } probes)
                {
                    const string probeSetId = "$inline-negative-probes";
                    var identitiesByWord = IndexIdentitiesByWord(identities);
                    var members = probes.Select(word => word.Normalize(NormalizationForm.FormD)).Distinct(StringComparer.Ordinal)
                        .Select(word =>
                        {
                            var identity = identitiesByWord.TryGetValue(word, out var matches) && matches.Count == 1
                                ? matches[0] : null;
                            var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(word)));
                            return new ReviewWordSetMember("$probe:" + id, word, identity?.WritingSystemId ?? string.Empty,
                                identity?.WordformId, new ReviewWordSetSource("Trial inline negative probe", null), [], null, null);
                        }).ToArray();
                    var probeBytes = JsonSerializer.SerializeToUtf8Bytes(members);
                    var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(probeBytes));
                    sets.Add(new(probeSetId, "Inline negative probes", "negative", digest, members));
                    sources.Add(probeSetId, probeBytes);
                    if (selectedIds is not null) selectedIds = selectedIds.Append(probeSetId).ToArray();
                }
                var inputs = ReviewInputCapture.CaptureAsync(ProjectWorkspaceKey.Compute(project), request.ProposalId,
                    ParserIdentity.Read(parserPath)?.Sha256 is { } parserSha
                        ? ListedStemGuesses.ParserKey(parserSha, ListedStemGuesses.RefusedFor(project.FullFwDataPath)) : null, sets, selectedIds, ordinary, identities,
                    assertions, negatives, policyDigest: policyDigest, explicitWords: request.Words,
                    corpusWords: evidence.ProjectSummary.Texts.SelectMany(text => text.OccurrencesByWord.Keys)
                        .Select(word => word.Normalize(NormalizationForm.FormD)).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    declaredOnlyWords: declaredOnly.Count == 0 ? null : declaredOnly).GetAwaiter().GetResult() with
                    {
                        GainGate = configuration.GainGate,
                        ParsimonyBlockOn = configuration.ParsimonyBlockOn.Count == 0 ? null : configuration.ParsimonyBlockOn,
                        UnlistedWordSets = configuration.UnlistedWordSets is { Count: > 0 } unlisted ? unlisted : null,
                        UnregisteredWordSets = wordSetAudit.Unregistered is { Count: > 0 } unregistered ? unregistered : null,
                        UnreadableWordSets = wordSetAudit.Unreadable is { Count: > 0 } unreadable ? unreadable : null,
                        VariantForms = VariantFormCapture.Read(cache, request.ReviewProposal),
                        RecordImport = request.ReviewProposal is { } stored &&
                            RecordImportProvenance.WritesEveryOperation(ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(stored))),
                    };
                inputs = inputs with { DeclaredGate = DeclaredTrialGatePolicy.Capture(configuration, inputs, GainWords(request.ExpectedGain)) };
                var affected = request.Affected;
                if (affected is not null)
                {
                    var held = ordinary.Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
                    affected = affected with
                    {
                        GateWords = sets.Where(set => selected.Contains(set.Id)).SelectMany(set => set.Members)
                            .Select(member => member.Word.Normalize(NormalizationForm.FormC)).Where(word => !held.Contains(word))
                            .Distinct(StringComparer.Ordinal).Count(),
                    };
                }
                IReadOnlyList<ReviewBaselinePartition>? suppliedBaselines = null;
                if (request.BaselineAssessmentIds is { } assessmentIds)
                {
                    var partitions = ReviewInputPartitions.Create(inputs);
                    if (partitions.Count > 1)
                        throw new InvalidOperationException("Supplied Baseline Assessments do not identify writing-system partitions.");
                    var expectedWords = inputs.Cases.Select(item => item.Word).ToHashSet(StringComparer.Ordinal);
                    foreach (var id in assessmentIds)
                    {
                        var assessment = new AssessmentRepository(database).Get(id);
                        var baseline = JsonSerializer.Deserialize<BaselineToken>(assessment.BaselineToken, MotifJson.CreateOptions());
                        if (baseline != evidence.Baseline.Token || !expectedWords.SetEquals(assessment.Selection.Words))
                            throw new InvalidOperationException("The supplied Baseline Assessment does not match the captured review scope.");
                    }
                    if (partitions.Count == 1)
                        suppliedBaselines = [new(partitions[0].WritingSystemId, [], assessmentIds.ToArray(), assessmentIds.ToArray())];
                }
                foreach (var check in manifestChecks) check.Manifest.EnsureSourceUnchanged(check.Path);
                foreach (var check in selectionChecks)
                    if (new NamedSelectionRepository(database).Get(check.Name)?.Revision != check.Revision)
                        throw new InvalidOperationException($"Selection '{check.Name}' changed during review capture.");
                var appliedAfter = SourceValidatedDecisions.Read(database);
                if (!applied.ReviewDecisions.SequenceEqual(appliedAfter.ReviewDecisions) ||
                    !applied.Unreadable.SequenceEqual(appliedAfter.Unreadable))
                    throw new InvalidOperationException("Applied source decisions changed during review capture.");
                var baselineFileDigest = "sha256:" + Convert.ToHexStringLower(SIL.Motif.Host.FileDigestMemo.HashFileBytes(
                    evidence.Baseline.FwDataPath, FileShare.Read, 128 * 1024, FileOptions.SequentialScan));
                var sidecars = SIL.Motif.Worker.Baselines.ProgressSourceIdentity.CaptureSidecars(evidence.Baseline.FwDataPath)
                    ?? throw new InvalidOperationException("The Baseline writing-system files changed during review capture.");
                var submitted = SubmittedForms(inputs, ordinary, sets);
                var byCase = inputs.Cases.ToDictionary(item => item.CaseKey, StringComparer.Ordinal);
                var expansions = ReviewInputPartitions.Create(inputs).SelectMany(partition =>
                {
                    var casing = partition.WritingSystemId is { } writingSystem && cache.WritingSystemFactory.GetWsFromStr(writingSystem) == 0
                        ? LowercasePass.None : LowercasePass.ForCache(cache, partition.WritingSystemId);
                    return partition.CaseKeys.Select(key => (Key: key, Form: casing.LowercaseOf(byCase[key].Word)));
                }).Where(item => item.Form is not null).ToDictionary(item => item.Key, item => item.Form!, StringComparer.Ordinal);
                var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(inputs, sources)
                    { SubmittedForms = submitted, BeforeExpansionForms = expansions, Baseline = evidence.Baseline.Token,
                        Scope = scope, Limits = limits, BaselineFile = evidence.Baseline.FwDataPath,
                        BaselineFileDigest = baselineFileDigest, BaselineSidecarDigest = sidecars.Digest });
                if (onPinned is not null)
                {
                    var pin = ReviewInputArtifacts.PinInFlight(database.FullPath, reference.Sha256);
                    try { onPinned(pin); }
                    catch { pin.Dispose(); throw; }
                }
                return CommandOutcome<EnqueueTrialRequest>.Success(request with
                {
                    Words = inputs.Cases.Select(item => item.Word).Distinct(StringComparer.Ordinal).ToArray(),
                    AllWords = false,
                    WholeCorpus = corpusSources is not null,
                    UnreadSource = read is { Succeeded: false } ? read.Refusal!.Message : null,
                    Affected = affected,
                    Limits = limits,
                    ReviewInputs = reference,
                    ReviewSnapshot = inputs,
                    ReviewBaselines = suppliedBaselines,
                    ReviewBeforeExpansions = expansions,
                });
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<EnqueueTrialRequest>.Refused(Queries.ProjectWorkLimit.InvalidConfiguration(project, exception));
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or
                SIL.Motif.Projection.ProjectWritingSystemsUnavailableException))
            {
                return CommandOutcome<EnqueueTrialRequest>.Refused(new Refusal(
                    RefusalCodes.TrialReviewInputUnavailable, FailureReason.Refused, exception.Message));
            }
        });
    }

    /// <summary>The words' identities and the assertions a Trial judges their readings against.</summary>
    internal sealed record Expectations(IReadOnlyList<ReviewProjectWordIdentity> Identities,
        IReadOnlyList<ReviewAssertion> Assertions, IReadOnlyList<ReviewNegativeExpectation> Negatives,
        SourceValidatedDecisions Applied);

    internal static Expectations ReadExpectations(MotifDatabase database, LcmCache cache, string proposalId)
    {
        var identities = ReviewWordIdentityProjection.Read(cache);
        var approved = ReviewExpectationProjection.ReadApproved(cache).Values.SelectMany(value => value).ToArray();
        var applied = SourceValidatedDecisions.Read(database);
        var decisions = ExcludingCandidate(applied.ReviewDecisions, proposalId);
        var source = ReviewExpectationProjection.ReadSourceValidated(cache, decisions)
            .Values.SelectMany(value => value).ToArray();
        var negatives = ReviewExpectationProjection.ReadReviewedNegatives(ParsimonyExpectationProjectionBuilder.Build(cache));
        return new Expectations(identities, approved.Concat(source).ToArray(), negatives, applied);
    }

    // The declared [gate] word-sets, with the files and Selections read so a caller can see whether they moved.
    internal static void ReadGateSets(MotifDatabase database, ProjectLocator project, ProjectConfiguration configuration,
        ProjectSummarySnapshot? projectSummary, Expectations expectations, List<ReviewCaptureSet> sets,
        Dictionary<string, byte[]> sources, List<(ReviewWordSetManifest Manifest, string Path)> manifestChecks,
        List<(string Name, long Revision)> selectionChecks, IReadOnlyCollection<string>? only = null)
    {
        var (identities, assertions, _, _) = expectations;
        var selected = new HashSet<string>(only ?? configuration.GateWordSets ?? [], StringComparer.Ordinal);
        var configurationPath = ProjectConfigurationReader.PathFor(project);
        Dictionary<string, List<ReviewProjectWordIdentity>>? identitiesByWord = null;
        Dictionary<string, string[]>? expectationIdsByWordform = null;
        foreach (var set in configuration.ReviewWordSets)
        {
            if (!selected.Contains(set.Id)) continue;
            if (set.Manifest is not null)
            {
                var path = set.ResolveManifestPath(configurationPath)!;
                var manifest = ReviewWordSetManifestReader.Read(path, set.Role);
                sources.Add(set.Id, manifest.SourceBytes);
                manifestChecks.Add((manifest, path));
                sets.Add(new(set.Id, set.Name, set.Role, manifest.SourceDigest, manifest.Members.ToArray()));
                continue;
            }
            var selection = new NamedSelectionRepository(database).Get(set.Selection!)
                ?? throw new InvalidOperationException($"Review set '{set.Id}' names a missing Selection.");
            selectionChecks.Add((selection.Name, selection.Revision));
            var resolved = CurrentEvidenceQuery.ResolveSelection(projectSummary ??
                throw new InvalidOperationException("A published Baseline is required to capture review inputs."), selection);
            if (!resolved.Succeeded) throw new InvalidOperationException(resolved.Refusal!.Message);
            identitiesByWord ??= IndexIdentitiesByWord(identities);
            expectationIdsByWordform ??= IndexExpectationIdsByWordform(assertions);
            var members = resolved.Value!.Selection.Words.SelectMany(word =>
            {
                IEnumerable<ReviewProjectWordIdentity?> candidates = identitiesByWord.TryGetValue(word, out var matches) && matches.Count > 0
                    ? matches.Cast<ReviewProjectWordIdentity?>() : new ReviewProjectWordIdentity?[] { null };
                return candidates.Select(identity =>
                {
                    var expectationIds = identity is not null && expectationIdsByWordform.TryGetValue(identity.WordformId, out var ids)
                        ? ids : [];
                    var caseId = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                        Encoding.UTF8.GetBytes((identity?.WritingSystemId ?? string.Empty) + "\0" + word +
                            "\0" + (identity?.WordformId ?? string.Empty))));
                    return new ReviewWordSetMember(caseId, word, identity?.WritingSystemId ?? string.Empty,
                        identity?.WordformId, new ReviewWordSetSource("selection:" + selection.Name, null),
                        expectationIds, null, null);
                });
            }).ToArray();
            var selectionBytes = JsonSerializer.SerializeToUtf8Bytes(selection);
            sources.Add(set.Id, selectionBytes);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(selectionBytes));
            sets.Add(new(set.Id, set.Name, set.Role, digest, members));
        }
    }

    private static Dictionary<string, List<ReviewProjectWordIdentity>> IndexIdentitiesByWord(
        IReadOnlyList<ReviewProjectWordIdentity> identities)
    {
        var index = new Dictionary<string, List<ReviewProjectWordIdentity>>(StringComparer.Ordinal);
        foreach (var identity in identities)
        {
            if (!index.TryGetValue(identity.Word, out var list))
                index[identity.Word] = list = [];
            list.Add(identity);
        }
        return index;
    }

    private static Dictionary<string, string[]> IndexExpectationIdsByWordform(
        IReadOnlyList<ReviewAssertion> assertions)
    {
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var item in assertions)
        {
            if (!Guid.TryParse(item.Morphology?.SourceWordformGuid, out var guid)) continue;
            var wordformId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value;
            if (!grouped.TryGetValue(wordformId, out var list))
                grouped[wordformId] = list = [];
            list.Add(item.Id);
        }
        var result = new Dictionary<string, string[]>(grouped.Count, StringComparer.Ordinal);
        foreach (var (wordformId, ids) in grouped)
            result[wordformId] = ids.Distinct(StringComparer.Ordinal).ToArray();
        return result;
    }

    private static IEnumerable<string> GainWords(IEnumerable<string>? lines) =>
        (lines ?? []).Select(line => line.Split('\t', 2)[0].Trim()).Where(word => word.Length > 0);

    // No Baseline or review sets: declared words join the list here, or the Trial is refused.
    private static CommandOutcome<EnqueueTrialRequest> WithDeclaredOnly(EnqueueTrialRequest request,
        IReadOnlyList<string>? ordinaryWords, IReadOnlyList<string>? selectionWords)
    {
        var declared = TrialDeclaredWords.Of(request.ExpectedLosses, request.ExpectedGoldDoubled, request.ExpectedCapped, request.ExpectedGain, request.ExpectedOpen,
            request.ExpectedLostReadings);
        if (declared.Count == 0) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        var sample = ordinaryWords ?? (request.AllWords ? null : selectionWords);
        if (sample is null)
            return CommandOutcome<EnqueueTrialRequest>.Refused(new Refusal(RefusalCodes.TrialReviewInputUnavailable,
                FailureReason.Refused, "Declared words cannot be added to this Trial's words without a Baseline. " +
                "Next: run `motif baseline`, or pass --words <file>."));
        return CommandOutcome<EnqueueTrialRequest>.Success(request with
        {
            Words = [.. TrialDeclaredWords.Merge(sample, declared.Select(word => word.Normalize(NormalizationForm.FormD)))],
            AllWords = false,
        });
    }

    private static Dictionary<string, string> SubmittedForms(FrozenReviewInputs inputs, IReadOnlyList<string> ordinary,
        IReadOnlyList<ReviewCaptureSet> sets)
    {
        var literal = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in ordinary) literal.TryAdd(word.Normalize(NormalizationForm.FormD), word);
        var named = new Dictionary<(string?, string), string>();
        var active = inputs.Sets.Select(set => set.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var member in sets.Where(set => active.Contains(set.Id)).SelectMany(set => set.Members))
        {
            var writingSystem = string.IsNullOrWhiteSpace(member.WritingSystemId) ? null : member.WritingSystemId;
            named.TryAdd((writingSystem, member.Word.Normalize(NormalizationForm.FormD)), member.Word);
        }
        return inputs.Cases.Select(item => (item.CaseKey, item.Word, Submitted: literal.GetValueOrDefault(item.Word)
                ?? named.GetValueOrDefault((item.WritingSystemId, item.Word)) ?? item.Word))
            .Where(item => item.Submitted != item.Word)
            .ToDictionary(item => item.CaseKey, item => item.Submitted, StringComparer.Ordinal);
    }

    internal static IReadOnlyList<ReviewSourceDecision> ExcludingCandidate(
        IReadOnlyList<ReviewSourceDecision> decisions, string proposalId)
    {
        if (!SIL.Motif.Contract.Ids.CanonicalId.TryParse(proposalId, out var candidate)) return decisions;
        return decisions.Where(decision => !SIL.Motif.Contract.Ids.CanonicalId.TryParse(decision.ProposalId, out var source) ||
            source != candidate).ToArray();
    }
}
