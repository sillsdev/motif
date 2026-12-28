using System.Collections.Concurrent;
using System.Globalization;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Host.PanGloss;

/// <summary>One PanGloss run's admission: its class, word count, slot wait and the time it ran beside another job.</summary>
/// <param name="JobId">The run's diagnostic label.</param>
/// <param name="JobClass">The lane the run queued in.</param>
/// <param name="Words">The words the run named, or 0 when it names none.</param>
/// <param name="Waited">How long it waited for a slot after the first failed attempt.</param>
/// <param name="Overlapped">How long a small run ran while another job held the batch slots.</param>
public sealed record PanGlossAdmission(
    string JobId, PanGlossJobClass JobClass, int Words, TimeSpan Waited, TimeSpan Overlapped);

/// <summary>The admissions of every PanGloss run queued within one <see cref="PanGlossSlotWait.Collect"/> scope.</summary>
public sealed class PanGlossAdmissionLog : IDisposable
{
    private readonly ConcurrentQueue<PanGlossAdmission> _entries = new();
    private readonly PanGlossAdmissionLog? _previous;

    internal PanGlossAdmissionLog(PanGlossAdmissionLog? previous) => _previous = previous;

    /// <summary>Whether the command's own word list is short enough that each of its batches starts in the small lane.</summary>
    internal bool SmallByList { get; set; }

    /// <summary>The admissions recorded so far, in completion order.</summary>
    public IReadOnlyList<PanGlossAdmission> Entries => _entries.ToArray();

    internal void Add(PanGlossAdmission admission) => _entries.Enqueue(admission);

    /// <summary>Raises a notice when a run collected here shared the machine with another job.</summary>
    internal void TellOverlap()
    {
        var overlapped = Entries.Sum(entry => entry.Overlapped.TotalSeconds);
        if (overlapped < 1) return;
        InvocationOutput.Notice(NoticeKinds.Info, string.Create(CultureInfo.InvariantCulture,
            $"motif: the parse ran beside another parser job for {overlapped:0} s, so both may have been slower."));
    }

    /// <summary>Ends collection and restores the earlier scope.</summary>
    public void Dispose() => PanGlossSlotWait.Reinstate(_previous);
}
