using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

internal static class TrialScratchRetention
{
    private const string RemoveMarker = ".motif-discard-scratch";

    internal static WorkerMutexOwner Lock(string directory) => MachineScope.Lock(LockKind.TrialScratch, directory);

    internal static void PruneProject(MotifDatabase database, string workspaceKey, string currentJobId)
    {
        var jobs = new JobRepository(database).ListByProjectAndKind(workspaceKey, TrialJobHandler.TrialKind);
        var proposals = ProposalStatuses(database);
        var protectedJobs = ReviewReportRetention.ProtectedTrialJobs(database);
        var candidates = jobs.Where(job => job.JobId == currentJobId || JobStateMachine.IsTerminal(job.Status))
            .Where(job => IsOwn(TrialScratchPath.ForJob(job.JobId), workspaceKey))
            .Where(job => !protectedJobs.Contains(job.JobId))
            .OrderByDescending(job => job.CreatedUtc, StringComparer.Ordinal)
            .ThenByDescending(job => job.JobId, StringComparer.Ordinal).ToArray();
        foreach (var job in candidates.Where(job => IsMarkedForDeletion(TrialScratchPath.ForJob(job.JobId)) || !CanKeep(job, proposals)))
            TryDelete(TrialScratchPath.ForJob(job.JobId));
        foreach (var job in candidates.Where(job => Directory.Exists(TrialScratchPath.ForJob(job.JobId)) &&
                     !IsMarkedForDeletion(TrialScratchPath.ForJob(job.JobId)) && CanKeep(job, proposals)).Skip(MaximumCount()))
            TryDelete(TrialScratchPath.ForJob(job.JobId));
        TrySweepReviewInputs(database);
    }

    // An unmarked folder has no owner to delete it for, so only the age sweep removes it.
    private static bool IsOwn(string directory, string workspaceKey) =>
        Directory.Exists(directory) && TrialScratchPath.OwnerOf(directory) == workspaceKey;

    private static Dictionary<string, string> ProposalStatuses(MotifDatabase database)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, Status FROM Proposals;";
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    private static bool CanKeep(JobRecord job, IReadOnlyDictionary<string, string> proposals)
    {
        try
        {
            var id = ProposalRevisionReference.ProposalIdOf(job.InputJson);
            return id is null || proposals.TryGetValue(id, out var status) && status != ProposalLifecycle.ToWire(ProposalStatus.Applied);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or
            ArgumentException or InvalidOperationException or ContractParseException) { return true; }
    }

    internal static IReadOnlyList<string> JobsForProposal(MotifDatabase database, CanonicalId proposalId)
    {
        var jobs = new List<string>();
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT JobId, InputJson FROM Jobs JOIN JobPayloads USING (JobId) WHERE Kind = $kind;";
        command.Parameters.AddWithValue("$kind", TrialJobHandler.TrialKind);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (ProposalRevisionReference.ProposalIdOf(reader.GetString(1)) == proposalId.Value)
                jobs.Add(reader.GetString(0));
        return jobs;
    }

    internal static void DeleteJobs(IEnumerable<string> jobIds, string workspaceKey)
    {
        foreach (var directory in jobIds.Select(TrialScratchPath.ForJob).Where(folder => IsOwn(folder, workspaceKey)))
            TryDelete(directory, markIfBusy: true);
    }

    internal static void DeleteProposal(MotifDatabase database, CanonicalId proposalId)
    {
        try { DeleteJobs(JobsForProposal(database, proposalId), ProjectWorkspaceKey.Compute(database.Project)); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        TrySweepReviewInputs(database);
    }

    internal static void TrySweepReviewInputs(MotifDatabase database)
    {
        try { ReviewInputArtifacts.TrySweep(database); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or JsonException or Microsoft.Data.Sqlite.SqliteException or ArgumentException or
            ContractParseException) { }
    }

    internal static bool IsMarkedForDeletion(string directory) => File.Exists(Path.Combine(directory, RemoveMarker));

    internal static void TryDelete(string directory, bool markIfBusy = false)
    {
        try
        {
            var parent = Path.GetDirectoryName(MachineScope.FullPath(directory));
            if (parent is null || (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 ||
                !Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            using var lease = Lock(directory);
            if (lease.TryAcquire()) Directory.Delete(directory, recursive: true);
            else if (markIfBusy)
            {
                File.WriteAllText(Path.Combine(directory, RemoveMarker), string.Empty);
                if (lease.TryAcquire()) Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <param name="projects">Each project this sweep can read.</param>
    /// <param name="leftAlone">Owners this sweep cannot read, whose folders stay; read once every project is read.</param>
    public static void Sweep(IEnumerable<(MotifDatabase Database, string WorkspaceKey)> projects,
        IReadOnlySet<string>? leftAlone = null) =>
        Sweep(projects, TrialScratchPath.Root, leftAlone: leftAlone);

    internal static void Sweep(IEnumerable<(MotifDatabase Database, string WorkspaceKey)> projects, string root,
        TimeSpan? maximumAge = null, DateTime? nowUtc = null, IReadOnlySet<string>? leftAlone = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return;
        // Keyed by owner too: a copied store carries job ids, and its records must not decide the original's folder.
        var swept = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<(string Owner, string Name)>();
        var known = new HashSet<(string Owner, string Name)>();
        var keepable = new List<(string Owner, string Name, string CreatedUtc, string JobId)>();
        foreach (var (database, workspaceKey) in projects)
        {
            swept.Add(workspaceKey);
            var jobs = new JobRepository(database).ListByProjectAndKind(workspaceKey, TrialJobHandler.TrialKind);
            var proposals = ProposalStatuses(database);
            var protectedJobs = ReviewReportRetention.ProtectedTrialJobs(database);
            (string Owner, string Name) Key(string jobId) =>
                (workspaceKey, Path.GetFileName(TrialScratchPath.ForJob(jobId)));
            foreach (var jobId in protectedJobs) active.Add(Key(jobId));
            foreach (var job in jobs)
            {
                known.Add(Key(job.JobId));
                if (!JobStateMachine.IsTerminal(job.Status) || protectedJobs.Contains(job.JobId)) active.Add(Key(job.JobId));
            }
            keepable.AddRange(jobs.Where(job => JobStateMachine.IsTerminal(job.Status) && CanKeep(job, proposals))
                .Where(job => Directory.Exists(Path.Combine(root, Key(job.JobId).Name)))
                .Select(job => (workspaceKey, Key(job.JobId).Name, job.CreatedUtc, job.JobId)));
        }

        // An owner that no swept store answers to (a moved project, a damaged marker) counts as no owner.
        string? Owner(string directory) =>
            TrialScratchPath.OwnerOf(directory) is { } recorded && swept.Contains(recorded) ? recorded : null;
        var kept = keepable.GroupBy(job => job.Owner)
            .SelectMany(project => project
                .Where(job => (Owner(Path.Combine(root, job.Name)) ?? job.Owner) == job.Owner)
                .OrderByDescending(job => job.CreatedUtc, StringComparer.Ordinal)
                .ThenByDescending(job => job.JobId, StringComparer.Ordinal).Take(MaximumCount()))
            .Select(job => (job.Owner, job.Name)).ToHashSet();

        var cutoff = (nowUtc ?? DateTime.UtcNow) - (maximumAge ?? MaximumAge());
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(directory);
            if (name.Length != 64 || name.Any(character => !Uri.IsHexDigit(character))) continue;
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                if (TrialScratchPath.OwnerOf(directory) is { } held && leftAlone?.Contains(held) == true) continue;
                var owner = Owner(directory);
                bool Named(HashSet<(string Owner, string Name)> set) =>
                    owner is null ? set.Any(entry => entry.Name == name) : set.Contains((owner, name));
                if (Named(active)) continue;
                if (IsMarkedForDeletion(directory) || (!Named(kept) && ((owner is not null && Named(known)) ||
                    Directory.GetLastWriteTimeUtc(directory) < cutoff))) TryDelete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static int MaximumCount() => 3;

    private static TimeSpan MaximumAge() => TimeSpan.FromHours(24);
}
