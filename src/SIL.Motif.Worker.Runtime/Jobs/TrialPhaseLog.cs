using System.Diagnostics;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Collects the wall time of a Trial's phases so its receipt says where the time went.</summary>
internal sealed class TrialPhaseLog
{
    private readonly Dictionary<string, TrialPhase> _phases = new(StringComparer.Ordinal);

    /// <summary>Adds the CLI's phases the Trial was queued with.</summary>
    internal void AddRange(IEnumerable<TrialPhase>? phases)
    {
        foreach (var phase in phases ?? [])
        {
            Add(phase.Name, phase.Seconds, phase.Note, phase.Detail, phase.Words);
            var updated = _phases[phase.Name];
            if (phase.Reason is { } reason) updated = updated with { Reason = reason };
            if (phase.ProjectLoads is { } loads) updated = updated with { ProjectLoads = loads };
            if (phase.Stages is { } stages) updated = updated with { Stages = stages };
            _phases[phase.Name] = updated;
        }
    }

    /// <summary>Adds seconds to a phase; a phase that happens in several partitions sums.</summary>
    internal void Add(string name, double seconds, string? note = null, string? detail = null, int? words = null)
    {
        var current = _phases.GetValueOrDefault(name) ?? new TrialPhase(name, 0);
        // Several runs in one phase each keep their note, so a summed phase can still be attributed.
        var joined = note is null ? current.Note : current.Note is null ? note : current.Note + "; " + note;
        _phases[name] = current with
        {
            Seconds = current.Seconds + Math.Max(0, seconds), Note = joined, Detail = detail ?? current.Detail,
            Words = words is null ? current.Words : (current.Words ?? 0) + words,
        };
    }

    internal static double Since(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;

    /// <summary>The phases of <paramref name="order"/> that were added, in that order.</summary>
    internal IReadOnlyList<TrialPhase> Recorded(IReadOnlyList<string> order) => order.Where(_phases.ContainsKey)
        .Select(name => _phases[name] with { Seconds = Math.Round(_phases[name].Seconds, 3) }).ToArray();

    /// <summary>Every phase in its stable order; one that did not run reads 0 and is noted as such.</summary>
    internal IReadOnlyList<TrialPhase> Snapshot() => TrialPhaseNames.All.Select(name =>
        _phases.TryGetValue(name, out var phase)
            ? phase with { Seconds = Math.Round(phase.Seconds, 3) }
            : new TrialPhase(name, 0) { Note = TrialPhaseNames.NotRun }).ToArray();
}
