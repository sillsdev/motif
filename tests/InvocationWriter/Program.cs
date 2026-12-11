using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;

// Appends records to a shared folder from its own process. Arguments: <folder> <label prefix> <count>
if (args.Length != 3 || !int.TryParse(args[2], out var count)) return 2;
using var folder = PanGlossInvocationStore.RelocateForTest(args[0]);
for (var index = 0; index < count; index++)
    PanGlossInvocationStore.Append(new PanGlossInvocation(0, $"{args[1]}-{index}", "screen", ["pangloss"], "/w", [], "1.0",
        "2026-12-10T00:00:00.0000000Z", 0.1, 0, "completed", null, null, null));
return 0;
