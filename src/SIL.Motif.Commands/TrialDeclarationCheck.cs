using System.Text;
using SIL.LCModel;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>The declaration files a command line read, kept so a refusal names each line as an editor numbers it.</summary>
internal sealed record DeclarationSources(
    string? LossFile, IReadOnlyList<(ExpectationLine Line, string? Bad)>? Losses,
    string? LostReadingFile, IReadOnlyList<string>? LostReadings);

/// <summary>
/// Finds, before a Trial parses, the <c>--expect-loss</c> and <c>--expect-lost-reading</c> lines whose id has the
/// wrong form, names nothing in the Baseline or is not a reading of its word. A line only the changed grammar could
/// bear out is left to the report: an id the Draft creates, a word with no stored Baseline parse, any reading
/// identity when the Draft merges or retargets, and an <c>@reading:</c> identity.
/// </summary>
internal static class TrialDeclarationCheck
{
    internal const int MaxShown = 20;
    private const int MaxQuoted = 80;

    private sealed record Loss(int Line, string Word, string Id);

    private sealed record Cause(int Line, string What);

    internal static Refusal? Check(EnqueueTrialRequest request, string? parserPath, CancellationToken cancellationToken)
    {
        var sources = request.Declarations;
        var lossName = sources?.LossFile ?? "expect_loss";
        var lostName = sources?.LostReadingFile ?? "expect_lost_reading";
        var bad = new List<(string Source, int Line, string Why)>();
        var losses = Losses(request, sources, lossName, bad);
        var reasons = Reasons(request, sources);
        var causes = Causes(sources?.LostReadings ?? request.ExpectedLostReadings ?? [], lostName, bad);
        if (losses.Count > 0 || causes.Count > 0 || reasons.Count > 0)
        {
            var judged = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            {
                Judge(database, project, request, parserPath, losses, reasons, causes, lossName, lostName, bad,
                    cancellationToken);
                return CommandOutcome<string>.Success("judged");
            });
            if (!judged.Succeeded) return judged.Refusal;
        }
        if (bad.Count == 0) return null;
        var message = new StringBuilder($"{bad.Count} declaration {(bad.Count == 1 ? "line" : "lines")} " +
            "cannot match anything, so nothing was parsed. Correct them and run the Trial again.");
        foreach (var (source, line, why) in bad.OrderBy(item => item.Source, StringComparer.Ordinal)
                     .ThenBy(item => item.Line).Take(MaxShown))
        {
            // Line 0 is a fault of two lines together, and its text names them.
            message.Append('\n');
            if (line > 0) message.Append(source).Append(" line ").Append(line).Append(": ");
            message.Append(why);
        }
        if (bad.Count > MaxShown) message.Append('\n').Append(bad.Count - MaxShown).Append(" more bad lines.");
        return new Refusal(RefusalCodes.TrialDeclarationLinesInvalid, FailureReason.InvalidArgument,
            message.ToString(), new Dictionary<string, string> { ["badLines"] = bad.Count.ToString() });
    }

    private static string Quote(string text)
    {
        var one = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
        return "'" + (one.Length > MaxQuoted ? one[..MaxQuoted] + "..." : one) + "'";
    }

    private static List<Loss> Losses(EnqueueTrialRequest request, DeclarationSources? sources, string name,
        List<(string, int, string)> bad)
    {
        var losses = new List<Loss>();
        if (sources?.Losses is { } read)
        {
            foreach (var (line, problem) in read)
                if (problem is not null) bad.Add((name, line.Line, problem));
                else if (line.AnalysisId is { } id) losses.Add(new(line.Line, line.Word, id));
            return losses;
        }
        var lines = WordListFile.WithoutInlineReasons(request.ExpectedLosses ?? []);
        // A header row names the columns of every line after it, as the report reads it.
        var header = lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) is { } first &&
            AfterTrialLossDeclaration.Parse([first]).Count == 0 ? first : "";
        var number = 0;
        foreach (var line in lines)
        {
            number++;
            if (ReferenceEquals(line, header)) continue;
            // The report reads these lines with the same parser.
            foreach (var item in AfterTrialLossDeclaration.Parse([header, line]))
            {
                if (item.AnalysisId is not { } id) continue;
                if (Sha256Value.IsCanonical(id)) losses.Add(new(number, item.Word, id));
                else bad.Add((name, number, $"names the analysis id {Quote(id)}, which is not sha256: and 64 hex " +
                    "digits. Copy the id from the report, or leave its column empty."));
            }
        }
        return losses;
    }

    // Reasons of one unbroken run of text, which may turn out to be the Motif id of a Baseline object.
    private static List<Loss> Reasons(EnqueueTrialRequest request, DeclarationSources? sources)
    {
        IEnumerable<Loss> all = sources?.Losses is { } read
            ? read.Where(item => item.Bad is null && item.Line is { AnalysisId: null, Reason: not null })
                .Select(item => new Loss(item.Line.Line, item.Line.Word, item.Line.Reason!))
            : (request.ExpectedLosses ?? []).Select((line, index) => line.Split('\t') is [var word, var second]
                ? new Loss(index + 1, word, second.Trim()) : null).OfType<Loss>();
        return [.. all.Where(item => !WordListFile.IsNoReason(item.Id) && !item.Id.Any(char.IsWhiteSpace) &&
            CanonicalId.TryParse(item.Id, out _))];
    }

    private static List<Cause> Causes(IReadOnlyList<string> lines, string name, List<(string, int, string)> bad)
    {
        var causes = new List<Cause>();
        for (var index = 0; index < lines.Count; index++)
        {
            var (parsed, error) = LostReadingCauses.Parse([lines[index]], name);
            if (error is not null)
                bad.Add((name, index + 1, error[(error.IndexOf(": ", StringComparison.Ordinal) + 2)..]));
            else
                foreach (var (what, _) in parsed) causes.Add(new(index + 1, what));
        }
        if (bad.Count == 0 && LostReadingCauses.Parse(lines, name).Error is { } across)
            bad.Add((name, 0, across));
        return causes;
    }

    private static void Judge(MotifDatabase database, Contract.Projects.ProjectLocator project,
        EnqueueTrialRequest request, string? parserPath, IReadOnlyList<Loss> losses, IReadOnlyList<Loss> reasons,
        IReadOnlyList<Cause> causes,
        string lossName, string lostName, List<(string, int, string)> bad, CancellationToken cancellationToken)
    {
        Proposal? proposal = null;
        try { proposal = TrialTouchedWords.LoadProposal(database, request.ProposalId); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A Proposal that cannot be read is refused with its own reason when the Trial is queued.
        }
        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        if (proposal is null || baseline is null) return;
        using var scope = BaselineReadScope.Open(baseline.FwDataPath);
        var cache = scope.Cache;
        var created = proposal.Operations
            .SelectMany(operation => new[] { operation.EntityId?.Value, operation.StorageIdOverride?.Value })
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var cause in causes)
            if (WhyNot(cache, cause.What, created) is { } why) bad.Add((lostName, cause.Line, why));
        foreach (var reason in reasons)
            if (cache.ServiceLocator.ObjectRepository.IsValidObjectId(CanonicalId.Parse(reason.Id).ToGuid()))
                bad.Add((lossName, reason.Line, $"{Quote(reason.Id)} is a Motif id, not a reason, and no analysis " +
                    "id, which is sha256: and 64 hex digits. Copy the id from a report, or write the reason in words."));

        // Only a Dry Run knows merged or replaced identities, and supplied Assessments stand in for stored runs.
        if (losses.Count == 0 || parserPath is null || request.BaselineAssessmentIds is not null ||
            ProposalRetargets.Declares(proposal) ||
            proposal.Operations.Any(operation => operation.Kind.EndsWith("/merge", StringComparison.Ordinal)))
            return;
        var index = ScriptSpellingLookup.ReadIndex(request.FwDataPath);
        var casing = LowercasePass.ForCache(cache);
        var words = losses.Select(loss => (Loss: loss, Word: Spelled(loss.Word))).ToArray();
        var limits = request.Limits ??
            JobCommands.ResolveTrialLimits(database, project, null, parserPath)?.Limits ?? CheckCommand.DefaultLimits();
        if (TrialCollect(project) is not { } collect) return;
        var stored = CheckCommand.StoredReadingIds(database, baseline,
            words.Select(item => item.Word).Distinct(StringComparer.Ordinal).ToArray(), casing, collect, limits,
            cache, parserPath, cancellationToken);
        foreach (var (loss, word) in words)
        {
            var forms = casing.Expand([word]).Words;
            if (!forms.All(stored.ContainsKey) || forms.Any(form => stored[form].Contains(loss.Id))) continue;
            bad.Add((lossName, loss.Line, $"the analysis id {Quote(loss.Id)} is not a reading the Baseline has for " +
                $"{Quote(loss.Word)}. Copy the id from a report of this word."));
        }

        string Spelled(string word)
        {
            var spelled = index.IsEmpty ? null : index.Apply([word]);
            if (spelled is not null && ScriptWordRefusal.For(spelled) is null) word = spelled.Words[0];
            return word.Normalize(NormalizationForm.FormD);
        }
    }

    // The kinds the Before side collects, so the stored runs read here are ones it can take; null if unreadable.
    private static IReadOnlyList<AssessmentKind>? TrialCollect(Contract.Projects.ProjectLocator project)
    {
        try
        {
            var scopes = new ProjectConfigurationReader().Read(project).Scopes;
            var scope = scopes.FirstOrDefault(declared => declared.Name == AssessmentScopeConfiguration.DefaultName)
                ?? scopes[0];
            return AssessPlanner.ResolveCollect(null, scope.Collect, Enum.GetValues<AssessmentKind>(),
                followScopeCollect: true).Collect;
        }
        // An unreadable configuration leaves the ids to the report.
        catch (ProjectConfigurationException) { return null; }
    }

    // Why a cause names nothing a lost reading could hold, or null when it may.
    private static string? WhyNot(LcmCache cache, string what, IReadOnlySet<string> created)
    {
        var objects = cache.ServiceLocator.ObjectRepository;
        var split = what.IndexOf(':', StringComparison.Ordinal);
        if (!LostReadingCauses.IsCause(what))
        {
            if (split > 0 && what[..split] is "allomorph" or "msa" or "entry" or "inflection-type")
                return $"{Quote(what)} is a cause without its mark; write @{what[..split]}: and the Motif id.";
            var isId = Guid.TryParse(what, out var bare) ||
                CanonicalId.TryParse(what, out var canonical) && objects.IsValidObjectId(canonical.ToGuid());
            return isId ? $"{Quote(what)} is an id, not a word; write it after @allomorph:, @msa:, @entry: or " +
                "@inflection-type:." : null;
        }
        var kind = what[..split];
        var id = what[(split + 1)..];
        if (kind == "@reading")
            return Sha256Value.IsCanonical(id) ? null : $"{Quote(id)} is not sha256: and 64 hex digits.";
        if (Guid.TryParse(id, out var guid))
        {
            var meant = objects.TryGetObject(guid, out var named) ? Meant(kind, named) : null;
            return $"{Quote(id)} is a project GUID, and readings are named by Motif id" + (meant is null
                ? "; copy the line the report gives."
                : $": write {kind}:{CanonicalId.FromGuid(meant.Guid).Value}.");
        }
        if (created.Contains(id)) return null;
        if (!CanonicalId.TryParse(id, out var motifId))
            return $"{Quote(id)} is not a Motif id; copy the line the report gives.";
        if (!objects.TryGetObject(motifId.ToGuid(), out var found))
            return $"the Baseline has no object {Quote(id)}; copy the line the report gives.";
        if (Fits(kind, found)) return null;
        var other = Meant(kind, found);
        return $"{Quote(id)} is a {found.ClassName}, which {kind}: does not name" + (other is null
            ? "." : $"; write {kind}:{CanonicalId.FromGuid(other.Guid).Value}.");
    }

    private static bool Fits(string kind, ICmObject item) => kind switch
    {
        "@allomorph" => item is IMoForm,
        "@msa" => item is IMoMorphSynAnalysis,
        "@entry" => item is ILexEntry,
        _ => item is ILexEntryInflType,
    };

    // The one object of the wanted kind that an id names, directly or as the only one of its entry.
    private static ICmObject? Meant(string kind, ICmObject named)
    {
        if (Fits(kind, named)) return named;
        var entry = named as ILexEntry ?? named.Owner as ILexEntry;
        if (entry is null) return null;
        if (kind == "@entry") return entry;
        if (kind != "@allomorph") return null;
        IMoForm[] forms = entry.LexemeFormOA is { } lexeme
            ? [lexeme, .. entry.AlternateFormsOS] : [.. entry.AlternateFormsOS];
        return forms.Length == 1 ? forms[0] : null;
    }
}
