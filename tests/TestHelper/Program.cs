using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;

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

    // append-invocations <folder> <label prefix> <count>: records appended to a shared folder from another process
    case ["append-invocations", var folderPath, var prefix, var countText] when int.TryParse(countText, out var count):
    {
        using var folder = PanGlossInvocationStore.RelocateForTest(folderPath);
        for (var index = 0; index < count; index++)
            PanGlossInvocationStore.Append(new PanGlossInvocation(0, $"{prefix}-{index}", "screen", ["pangloss"], "/w", [], "1.0",
                "2026-12-10T00:00:00.0000000Z", 0.1, 0, "completed", null, null, null));
        return 0;
    }

    default:
        return 2;
}
