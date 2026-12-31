using System.Globalization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

switch (args)
{
    // hold-lock <lock name> <ready file> [<release file>]
    case ["hold-lock", var lockName, var readyFile, .. var rest] when rest.Length <= 1:
    {
        using var owner = WorkerMutexOwner.ForRoot(lockName);
        if (!owner.TryAcquire()) return 3;
        File.WriteAllText(readyFile, string.Empty);
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline && !(rest is [var releaseFile] && File.Exists(releaseFile)))
            Thread.Sleep(20);
        return 0;
    }

    // queue-run <slot 0> <slot 1> <ready file> <release file>: one whole-corpus run through the real slot queue
    case ["queue-run", var first, var second, var readyFile, var releaseFile]:
    {
        using var queue = new MachinePanGlossQueue([first, second]);
        await queue.RunAsync("other-process", (_, _) =>
        {
            File.WriteAllText(readyFile, string.Empty);
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (DateTime.UtcNow < deadline && !File.Exists(releaseFile))
                Thread.Sleep(20);
            return Task.FromResult(0);
        }, CancellationToken.None);
        return 0;
    }

    // append-invocations <folder> <label prefix> <count>: records appended to a shared folder from another process
    case ["append-invocations", var folderPath, var prefix, var countText] when int.TryParse(countText, out var count):
    {
        using var folder = PanGlossInvocationStore.RelocateForTest(folderPath);
        for (var index = 0; index < count; index++)
            PanGlossInvocationStore.Append(new PanGlossInvocation(0, $"{prefix}-{index}", "screen", ["pangloss"], "/w", [], "1.0",
                "2026-12-10T00:00:00.0000000Z", 0.1, 0, "completed", null, null, null));
        return 0;
    }

    // open-store <store> <fwdata> <project> <ready> <go> <result> [<timeout-s>]: races on an older store
    case ["open-store", var storePath, var fwdataPath, var projectName, var readyFile, var goFile, var resultFile, .. var rest]
        when rest.Length <= 1:
    {
        var timeoutSeconds = rest is [var secondsText] && int.TryParse(secondsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : 120;
        var project = new ProjectLocator(fwdataPath, projectName);
        var expectedSchema = MotifSchema.CurrentSchema;
        using var notices = StoreUpgradeNotices.Begin();
        // Warm SQLite before signalling ready so both processes enter OpenOwned together.
        using (var probe = new SqliteConnection("Data Source=:memory:"))
            probe.Open();
        File.WriteAllText(readyFile, string.Empty);
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!File.Exists(goFile))
        {
            if (DateTime.UtcNow >= deadline)
            {
                File.WriteAllText(resultFile, "timeout waiting for go file: " + goFile);
                return 4;
            }
            Thread.Sleep(5);
        }
        using var upgrade = StoreUpgradeRequest.Allow(deleteSavedResults: true);
        using var database = MotifDatabase.OpenOwned(storePath, project, expectedSchema, new Version(1, 0));
        using var db = database.OpenConnection();
        using var countCommand = db.CreateCommand();
        countCommand.CommandText = "SELECT COUNT(*) FROM Proposals;";
        var count = Convert.ToInt64(countCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        using var versionCommand = db.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt64(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        File.WriteAllText(resultFile, $"{count} {version} {notices.Notices.Count}");
        return 0;
    }

    // memory-limit <bytes> <result>: PanGloss's memory figures once this process is held to a heap limit
    case ["memory-limit", var limitText, var resultFile] when long.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out var limit):
    {
        var before = PanGlossMemoryLimit.PhysicalMemoryBytes();
        MemoryBudget.SetHardLimitForTest(limit);
        File.WriteAllText(resultFile, string.Create(CultureInfo.InvariantCulture,
            $"{before} {PanGlossMemoryLimit.PhysicalMemoryBytes()} {PanGlossMemoryLimit.FromEnvironment()} {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes}"));
        return 0;
    }

    // publish-review <store> <fwdata> <job> <before id> <after id> <bytes>: publishes a Trial under a heap limit
    case ["publish-review", var storePath, var fwdataPath, var jobId, var beforeId, var afterId, var limitText]
        when long.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out var limit):
    {
        using var database = MotifDatabase.OpenOwned(storePath, new ProjectLocator(fwdataPath, "project"),
            MotifSchema.CurrentSchema, new Version(1, 0));
        var reference = TrialJobInput.Parse(new JobRepository(database).Get(jobId)!.InputJson).ReviewInputs!;
        var cases = ReviewInputArtifacts.Read(database, reference).Inputs.Cases;
        var assessments = new AssessmentRepository(database);
        TrialReviewObservation[] Observed(string id) => cases.Zip(assessments.Get(id).Words!,
            (planned, word) => new TrialReviewObservation(planned.CaseKey, word.Word, word.Outcome, word.Morphology)).ToArray();
        var ledger = new TrialReviewLedger(jobId, reference, Observed(beforeId), Observed(afterId), []);
        MemoryBudget.SetHardLimitForTest(limit);
        await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId), ledger);
        return 0;
    }

    default:
        return 2;
}
