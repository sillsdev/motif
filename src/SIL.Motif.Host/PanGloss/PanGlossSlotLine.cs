using System.Diagnostics;
using System.Globalization;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// The line of processes waiting for the machine's whole-corpus parser slots, in the order they began to wait, so a
/// freed slot goes to whoever has waited longest rather than to whoever looks first.
/// </summary>
/// <remarks>
/// A file beside the slot locks lists the places. Each place is also a lock its waiter holds, so the operating system
/// frees a place whose process has died. A build that does not know the line ignores it, and so does a wait
/// that cannot read or replace the file.
/// </remarks>
internal sealed class PanGlossSlotLine
{
    /// <summary>How long a free slot waits for each place ahead before a later one may take it.</summary>
    internal static readonly TimeSpan TurnPatience = TimeSpan.FromSeconds(30);

    private readonly string _slotName;
    private readonly string _path;

    internal PanGlossSlotLine(IReadOnlyList<string> slotNames)
    {
        _slotName = slotNames[0];
        _path = PanGlossSlotHolder.PathFor(slotNames) + ".line";
    }

    // Numbers a lost or damaged file could hand out again while their places are still held.
    private const int NumbersToTry = 100;

    /// <summary>
    /// Takes the next place, or null when another process has the line at this moment or, with
    /// <paramref name="failed"/>, when this user cannot use it.
    /// </summary>
    internal Place? Join(out bool failed)
    {
        Place? place = null;
        var result = Locked(() =>
        {
            var (last, places) = Read();
            for (var sequence = last + 1; place is null && sequence <= last + NumbersToTry; sequence++)
            {
                var held = Lock(PlaceName(sequence));
                try
                {
                    if (!held.TryAcquire()) continue;
                    places.Add(sequence);
                    Write(sequence, places);
                    place = new Place(sequence, held);
                }
                finally
                {
                    if (place is null) held.Dispose();
                }
            }
        });
        failed = result == LineLock.Failed;
        return place;
    }

    /// <summary>
    /// How many live places are ahead of <paramref name="mine"/>, or of a newcomer when it is null; null when another
    /// process has the line at this moment or, with <paramref name="failed"/>, when this user cannot use it.
    /// </summary>
    internal int? Ahead(Place? mine, out bool failed)
    {
        var ahead = 0;
        var result = Locked(() =>
        {
            var (last, places) = Read();
            var dead = places.Where(sequence => mine is null || sequence < mine.Sequence).Where(sequence =>
            {
                using var probe = Lock(PlaceName(sequence));
                if (probe.TryAcquire()) return true;
                ahead++;
                return false;
            }).ToList();
            if (dead.Count > 0) Write(last, places.Except(dead).ToList());
        });
        failed = result == LineLock.Failed;
        return result == LineLock.Done ? ahead : null;
    }

    private enum LineLock { Done, Busy, Failed }

    private LineLock Locked(Action action)
    {
        try
        {
            using var line = Lock(_slotName + ".line");
            if (!line.TryAcquire()) return LineLock.Busy;
            action();
            return LineLock.Done;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceWarning("PanGloss slot line not used: {0}", exception.Message);
            return LineLock.Failed;
        }
    }

    private static WorkerMutexOwner Lock(string name) => new(name, machineWide: true, deleteLockFile: true);

    private string PlaceName(long sequence) =>
        _slotName + ".place." + sequence.ToString(CultureInfo.InvariantCulture);

    // The first line is the last sequence given out; each later line is a place.
    private (long Last, List<long> Places) Read()
    {
        if (!File.Exists(_path)) return (0, []);
        var numbers = File.ReadAllLines(_path)
            .Select(text => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .ToList();
        return numbers.Count == 0 ? (0, []) : (numbers.Max(), numbers.Skip(1).Where(n => n > 0).ToList());
    }

    private void Write(long last, IReadOnlyList<long> places)
    {
        var temporary = _path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            // A lock makes its own folder on Unix only; a Windows mutex makes none.
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllLines(temporary,
                places.Prepend(last).Select(number => number.ToString(CultureInfo.InvariantCulture)));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception leftover) when (leftover is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>One waiter's place; disposing it, or the process ending, gives it up.</summary>
    internal sealed class Place(long sequence, WorkerMutexOwner held) : IDisposable
    {
        internal long Sequence { get; } = sequence;

        public void Dispose() => held.Dispose();
    }
}
