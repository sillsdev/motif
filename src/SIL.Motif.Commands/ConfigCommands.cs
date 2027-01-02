using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands;

/// <summary>The <c>config</c> verb: showing a project's resolved Assessment configuration and registering review word sets.</summary>
/// <remarks>
/// <see cref="ProjectConfigurationReader"/> is the seam that turns <c>&lt;project&gt;.motif.toml</c>, or its
/// absence, into one resolved <see cref="ProjectConfiguration"/> with every default already applied; this
/// class only projects that result, the same way every other read verb projects its result.
/// </remarks>
public static class ConfigCommands
{
    /// <summary>The resolved project configuration.</summary>
    public static CommandOutcome<ProjectConfigurationProjection> Show(ShowConfigRequest request) =>
        ProjectStoreCommand.RunOperation(request.FwDataPath, () =>
        {
            var located = ProjectStoreCommand.LocateProject(request.FwDataPath);
            if (!located.Succeeded) return CommandOutcome<ProjectConfigurationProjection>.Refused(located.Refusal!);
            var project = located.Value!;
            try
            {
                var configuration = new ProjectConfigurationReader().Read(project);
                var audit = ReviewWordSetAudit.Scan(project, configuration);
                return CommandOutcome<ProjectConfigurationProjection>.Success(ToProjection(configuration, project, audit));
            }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<ProjectConfigurationProjection>.Refused(new Refusal(
                    RefusalCodes.ConfigInvalid, FailureReason.Refused, exception.Message,
                    new Dictionary<string, string> { ["configPath"] = ProjectConfigurationReader.PathFor(project) }));
            }
        });

    /// <summary>Turns a plain word list into a validated, registered, and optionally activated review word set.</summary>
    public static CommandOutcome<AddReviewWordSetResponse> AddWordSet(AddReviewWordSetRequest request) =>
        ProjectStoreCommand.RunOperation(request.FwDataPath, () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            var located = ProjectStoreCommand.LocateProject(request.FwDataPath);
            if (!located.Succeeded) return CommandOutcome<AddReviewWordSetResponse>.Refused(located.Refusal!);
            var project = located.Value!;

            if (string.IsNullOrWhiteSpace(request.Reason))
                return InvalidWordSet("--reason is required and cannot be blank; record why these words belong in the set.");
            if (string.IsNullOrWhiteSpace(request.ConfirmedBy))
                return InvalidWordSet("--confirmed-by is required and cannot be blank; record who confirmed the words (never activate unread lists).");
            if (request.Role is not ("negative" or "regression" or "reference"))
                return InvalidWordSet($"--role must be 'negative', 'regression', or 'reference', found '{request.Role}'.");
            if (string.IsNullOrWhiteSpace(request.WordsPath) || !File.Exists(request.WordsPath))
                return InvalidWordSet($"Word list file was not found: '{request.WordsPath}'.");

            var reason = request.Reason.Trim();
            var confirmedBy = request.ConfirmedBy.Trim();
            var words = ReadWordList(request.WordsPath);
            if (words.Count == 0)
                return InvalidWordSet($"Word list file '{request.WordsPath}' contains no words.");

            var configPath = ProjectConfigurationReader.PathFor(project);
            ProjectConfiguration configuration;
            try { configuration = new ProjectConfigurationReader().Read(project); }
            catch (ProjectConfigurationException exception)
            {
                return CommandOutcome<AddReviewWordSetResponse>.Refused(new Refusal(
                    RefusalCodes.ConfigInvalid, FailureReason.Refused, exception.Message,
                    new Dictionary<string, string> { ["configPath"] = configPath }));
            }

            var projectDir = Path.GetDirectoryName(project.FullFwDataPath)!;
            var configDir = Path.GetDirectoryName(configPath)!;
            try { _ = new ReviewWordSetConfiguration(request.Id, request.Name.Trim(), request.Role, null, request.Id + ".jsonl"); }
            catch (ArgumentException ex) { return InvalidWordSet(ex.Message); }
            var fullManifestPath = string.IsNullOrWhiteSpace(request.OutPath)
                ? MachineScope.FullPath(Path.Combine(projectDir, "SharedSettings", request.Id + ".jsonl"))
                : MachineScope.FullPath(Path.IsPathRooted(request.OutPath)
                    ? request.OutPath
                    : Path.Combine(projectDir, request.OutPath));
            var relativeManifestPath = Path.GetRelativePath(configDir, fullManifestPath).Replace('\\', '/');

            ReviewWordSetConfiguration newSet;
            try
            {
                newSet = new ReviewWordSetConfiguration(request.Id, request.Name.Trim(), request.Role, null, relativeManifestPath);
            }
            catch (ArgumentException ex)
            {
                return InvalidWordSet(ex.Message);
            }

            if (configuration.ReviewWordSets.Any(set => set.Id == newSet.Id))
                return InvalidWordSet($"Review word set '{newSet.Id}' is already registered in {Path.GetFileName(configPath)}.");
            if (File.Exists(fullManifestPath))
                return InvalidWordSet($"Destination manifest file already exists: '{fullManifestPath}'. Remove it or pass --out <new-file>.");

            string writingSystemId;
            if (!string.IsNullOrWhiteSpace(request.WritingSystemId))
            {
                writingSystemId = request.WritingSystemId.Trim();
            }
            else
            {
                try
                {
                    using var cache = new FwDataProjectLoader().LoadCache(project.FullFwDataPath);
                    writingSystemId = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    return InvalidWordSet($"Could not determine default vernacular writing system from project ({ex.Message}). Pass --ws <tag>.");
                }
                if (string.IsNullOrWhiteSpace(writingSystemId))
                    return InvalidWordSet("Project has no default vernacular writing system. Pass --ws <tag>.");
            }

            var updatedSets = configuration.ReviewWordSets.Append(newSet).ToArray();
            var updatedGateSets = request.Activate
                ? (configuration.GateWordSets ?? []).Append(newSet.Id).Distinct(StringComparer.Ordinal).ToArray()
                : configuration.GateWordSets;
            var updatedConfig = new ProjectConfiguration(
                configuration.Scopes,
                configuration.GateOnRegression,
                updatedSets,
                configuration.GainGate,
                configuration.ParsimonyBlockOn,
                configuration.ParsimonyFold,
                updatedGateSets)
            {
                ParserWorkLimit = configuration.ParserWorkLimit,
                SecondPassWorkLimit = configuration.SecondPassWorkLimit,
                AffectedBudgetMs = configuration.AffectedBudgetMs,
                MaxWords = configuration.MaxWords,
                RefuseListedStemGuesses = configuration.RefuseListedStemGuesses,
                DoubledSlop = configuration.DoubledSlop,
                MayRemoveUnknownAuthor = configuration.MayRemoveUnknownAuthor,
                TrialCanary = configuration.TrialCanary,
                RetentionBackups = configuration.RetentionBackups,
            };

            var citation = $"{reason} (confirmed by {confirmedBy})";
            var locator = Path.GetFileName(request.WordsPath);
            var manifestContent = BuildManifestJsonl(newSet.Id, writingSystemId, citation, locator, words);

            var manifestDir = Path.GetDirectoryName(fullManifestPath)!;
            Directory.CreateDirectory(manifestDir);
            var tempManifest = fullManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var manifestCreated = false;
            try
            {
                File.WriteAllText(tempManifest, manifestContent, new UTF8Encoding(false));
                _ = ReviewWordSetManifestReader.Read(tempManifest, newSet.Role);
                File.Move(tempManifest, fullManifestPath, overwrite: false);
                manifestCreated = true;

                var tempConfig = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(tempConfig, ProjectConfigurationFile.Render(updatedConfig), new UTF8Encoding(false));
                    _ = ProjectConfigurationFile.Parse(File.ReadAllText(tempConfig), configPath);
                    File.Move(tempConfig, configPath, overwrite: true);
                }
                catch
                {
                    TryDelete(tempConfig);
                    throw;
                }
            }
            catch (Exception ex) when (ex is ProjectConfigurationException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                TryDelete(tempManifest);
                if (manifestCreated) TryDelete(fullManifestPath);
                return InvalidWordSet($"Could not write review word set '{newSet.Id}': {ex.Message}");
            }

            return CommandOutcome<AddReviewWordSetResponse>.Success(new AddReviewWordSetResponse(
                newSet.Id,
                newSet.Name,
                newSet.Role,
                relativeManifestPath,
                fullManifestPath,
                configPath,
                writingSystemId,
                words.Count,
                request.Activate,
                updatedGateSets,
                reason,
                confirmedBy));
        });

    private static IReadOnlyList<string> ReadWordList(string path)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var words = new List<string>();
        foreach (var raw in File.ReadLines(path, Encoding.UTF8))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var key = trimmed.Normalize(NormalizationForm.FormD);
            if (!seen.Add(key)) continue;
            words.Add(trimmed.Normalize(NormalizationForm.FormC));
        }
        return words;
    }

    private static string BuildManifestJsonl(
        string id, string writingSystemId, string citation, string locator, IReadOnlyList<string> words)
    {
        var sb = new StringBuilder();
        sb.AppendLine("{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}");
        for (var i = 0; i < words.Count; i++)
        {
            var record = new
            {
                caseId = $"{id}-{(i + 1).ToString("D4", CultureInfo.InvariantCulture)}",
                word = words[i],
                writingSystemId,
                source = new { citation, locator },
                expectationRefs = Array.Empty<string>(),
            };
            sb.AppendLine(JsonSerializer.Serialize(record));
        }
        return sb.ToString();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static CommandOutcome<AddReviewWordSetResponse> InvalidWordSet(string message) =>
        CommandOutcome<AddReviewWordSetResponse>.Refused(new Refusal(
            RefusalCodes.ConfigWordSetInvalid, FailureReason.InvalidArgument, message));

    private static ProjectConfigurationProjection ToProjection(
        ProjectConfiguration configuration, ProjectLocator project, ReviewWordSetAuditResult audit) => new(
        configuration.GateOnRegression,
        configuration.Scopes
            .Select(scope => new AssessmentScopeProjection(
                scope.Name, scope.Query, scope.Assessor, scope.Collect,
                (long)scope.PerWordLimit.TotalMilliseconds, scope.PerWordParserWorkLimit))
            .ToArray()) {
            GateWordSets = configuration.GateWordSets,
            UnlistedWordSets = configuration.UnlistedWordSets is { Count: > 0 } unlisted ? unlisted : null,
            UnregisteredWordSets = audit.Unregistered is { Count: > 0 } unregistered ? unregistered : null,
            UnreadableWordSets = audit.Unreadable is { Count: > 0 } unreadable ? unreadable : null,
            ParsimonyBlockOn = configuration.ParsimonyBlockOn,
            ParsimonyFold = configuration.ParsimonyFold,
            ParserWorkLimit = configuration.ParserWorkLimit,
            SecondPassWorkLimit = configuration.SecondPassWorkLimit,
            AffectedBudgetMs = configuration.AffectedBudgetMs,
            MaxWords = configuration.MaxWords,
            MayRemoveUnknownAuthor = configuration.MayRemoveUnknownAuthor,
            RefuseListedStemGuesses = configuration.RefuseListedStemGuesses,
            RefuseListedStemGuessesNoEffect =
                configuration.RefuseListedStemGuesses && !ListedStemGuesses.GuessesRoots(project.FullFwDataPath)
                    ? "The project's root guessing is off, so there is no guess to refuse."
                    : null,
        };
}
