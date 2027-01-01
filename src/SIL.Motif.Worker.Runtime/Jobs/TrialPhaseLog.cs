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
            if (phase.Counts is { } counts) updated = updated with { Counts = counts };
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

    /// <summary>Adds work counts to a phase, summing values for repeated keys.</summary>
    internal void AddCount(string name, string key, long value)
    {
        var current = _phases.GetValueOrDefault(name) ?? new TrialPhase(name, 0);
        var counts = current.Counts is null
            ? new Dictionary<string, long>(StringComparer.Ordinal)
            : new Dictionary<string, long>(current.Counts, StringComparer.Ordinal);
        counts[key] = counts.GetValueOrDefault(key) + value;
        _phases[name] = current with { Counts = counts };
    }

    /// <summary>Attaches sub-stage timings and work counts to a phase when present.</summary>
    internal void SetDetails(string name, IReadOnlyDictionary<string, double>? stages,
        IReadOnlyDictionary<string, long>? counts)
    {
        var current = _phases.GetValueOrDefault(name) ?? new TrialPhase(name, 0);
        _phases[name] = current with
        {
            Stages = stages is { Count: > 0 } ? stages : current.Stages,
            Counts = counts is { Count: > 0 } ? counts : current.Counts,
        };
    }

    /// <summary>Sub-stage timings for the recorded phases in <paramref name="order"/>, or null when none were recorded.</summary>
    internal IReadOnlyDictionary<string, double>? SnapshotStages(IReadOnlyList<string> order)
    {
        Dictionary<string, double>? stages = null;
        foreach (var name in order)
        {
            if (!_phases.TryGetValue(name, out var phase)) continue;
            stages ??= new Dictionary<string, double>(StringComparer.Ordinal);
            stages[name] = Math.Round(phase.Seconds, 3);
        }
        return stages;
    }

    /// <summary>The work counts recorded for <paramref name="name"/>, or null when none were recorded.</summary>
    internal IReadOnlyDictionary<string, long>? SnapshotCounts(string name) =>
        _phases.TryGetValue(name, out var phase) && phase.Counts is { Count: > 0 } counts
            ? new Dictionary<string, long>(counts, StringComparer.Ordinal)
            : null;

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
