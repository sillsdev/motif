using SIL.Motif.Host.PanGloss;

// Arguments: <lock name> <ready file> [<release file>]; holds the lock until the release file exists or it is killed.
if (args.Length is < 2 or > 3) return 2;
using var owner = WorkerMutexOwner.ForRoot(args[0]);
if (!owner.TryAcquire()) return 3;
File.WriteAllText(args[1], string.Empty);
var deadline = DateTime.UtcNow.AddSeconds(120);
while (DateTime.UtcNow < deadline && !(args.Length == 3 && File.Exists(args[2])))
    Thread.Sleep(20);
return 0;
