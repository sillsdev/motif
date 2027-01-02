using System.Globalization;
using System.Text.Json;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>Where a Trial command's time went.</summary>
/// <param name="TotalSeconds">Seconds from the command's start to its end.</param>
/// <param name="Phases">The phases that took time, with the rest of the total as <see cref="TrialPhaseNames.NotNamed"/>.</param>
/// <param name="BeforeParsedAgain">Why a kept before side was refused and parsed again.</param>
public sealed record TrialTiming(double TotalSeconds, IReadOnlyList<TrialPhase> Phases, string? BeforeParsedAgain)
{
    /// <summary>Total non-overlapping seconds spent waiting for parser or small-lane slots.</summary>
    public double? ParserWaitSeconds { get; init; }

    /// <summary>Seconds in the total not accounted for by any named phase (clamped to zero or more).</summary>
    public double NotNamedSeconds { get; init; }
}

/// <summary>Builds and words the times a Trial's answer and its job carry.</summary>
public static class TrialTimes
{
    private const double WorthNaming = 10;

    /// <summary>The times a completed Trial job stored, or null when it stored none.</summary>
    public static TrialTiming? Of(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Status != JobStatus.Completed || job.ResultJson is null) return null;
        TrialPhase[]? stored;
        try
        {
            using var result = JsonDocument.Parse(job.ResultJson);
            if (!result.RootElement.TryGetProperty("phases", out var phases)) return null;
            stored = phases.Deserialize<TrialPhase[]>();
        }
        catch (JsonException) { return null; }
        if (stored is null) return null;
        double Seconds(string name) => stored.Where(phase => phase.Name == name).Sum(phase => phase.Seconds);
        // The job exists after CLI work (including before-side wait) and records its last two phases after completion.
        var beforeWait = BeforeSlotWaitOf(job.InputJson);
        var total = Seconds(TrialPhaseNames.CliPrequeue) + Seconds(TrialPhaseNames.ParseBefore) + beforeWait +
            Seconds(TrialPhaseNames.Cleanup) + Seconds(TrialPhaseNames.ReportPublish) +
            Math.Max(0, (Time(job.UpdatedUtc) - Time(job.CreatedUtc)).TotalSeconds);
        var shown = stored.Where(phase => phase.Note != TrialPhaseNames.NotRun)
            .Select(phase => new TrialPhase(phase.Name, phase.Seconds)
                { Words = phase.Words, Counts = phase.Counts, Detail = Queries.ParseRunLimits.ExtractCeilingNote(phase.Detail) }).ToArray();
        return Totalled(shown, total, stored.FirstOrDefault(phase => phase.Reason is not null)?.Reason);
    }

    /// <summary>
    /// The seconds during which a completed Trial among these attempts was underway, each moment counted once and none
    /// after <paramref name="until"/>. Null when none completed, or when a completed one stored no times.
    /// </summary>
    internal static double? SecondsUnderway(IReadOnlyList<JobRecord> attempts, DateTimeOffset until)
    {
        var spans = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var lineages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in attempts.Where(job => job.Status == JobStatus.Completed))
        {
            if (Of(job) is not { } times) return null;
            var created = Time(job.CreatedUtc);
            var held = Math.Max(0, (Time(job.UpdatedUtc) - created).TotalSeconds);
            var cli = BeforeSlotWaitOf(job.InputJson) + times.Phases
                .Where(phase => phase.Name is TrialPhaseNames.CliPrequeue or TrialPhaseNames.ParseBefore)
                .Sum(phase => phase.Seconds);
            spans.Add((created, created.AddSeconds(held + Math.Max(0, times.TotalSeconds - cli - held))));
            // A requeue copies the first attempt's CLI phases; that work ran once, before the first attempt was queued.
            if (lineages.Add(job.LogicalJobId) && attempts.FirstOrDefault(attempt =>
                    attempt.LogicalJobId == job.LogicalJobId && attempt.Attempt == 1) is { } first)
                spans.Add((Time(first.CreatedUtc).AddSeconds(-cli), Time(first.CreatedUtc)));
        }
        if (spans.Count == 0) return null;
        var total = TimeSpan.Zero;
        var covered = DateTimeOffset.MinValue;
        foreach (var (from, to) in spans.OrderBy(span => span.From))
        {
            var start = from > covered ? from : covered;
            var end = to < until ? to : until;
            if (end <= start) continue;
            total += end - start;
            covered = end;
        }
        return total.TotalSeconds;
    }

    /// <summary>The same phases under a total the running command measured itself.</summary>
    public static TrialTiming Totalled(IReadOnlyList<TrialPhase> phases, double totalSeconds, string? parsedAgain)
    {
        ArgumentNullException.ThrowIfNull(phases);
        var named = phases.Where(phase => !TrialPhaseNames.IsResidual(phase.Name)).ToList();
        var waitSeconds = Math.Round(named.Where(phase => phase.Name == TrialPhaseNames.ParserSlotWait)
            .Sum(phase => phase.Seconds), 3);
        var rest = Math.Max(0, totalSeconds - named.Where(phase => !TrialPhaseNames.IsPartOfAnother(phase.Name))
            .Sum(phase => phase.Seconds));
        var notNamedSeconds = Math.Round(rest, 3);
        if (notNamedSeconds > 0) named.Add(new TrialPhase(TrialPhaseNames.NotNamed, notNamedSeconds));
        return new(Math.Round(totalSeconds, 3), named, parsedAgain)
        {
            ParserWaitSeconds = waitSeconds > 0 ? waitSeconds : null,
            NotNamedSeconds = notNamedSeconds,
        };
    }

    private static double BeforeSlotWaitOf(string? inputJson)
    {
        if (string.IsNullOrWhiteSpace(inputJson)) return 0;
        try
        {
            using var input = JsonDocument.Parse(inputJson);
            if (!input.RootElement.TryGetProperty("cliPhases", out var cliPhases) ||
                cliPhases.ValueKind != JsonValueKind.Array)
                return 0;
            var phases = cliPhases.Deserialize<TrialPhase[]>();
            return phases?.Where(phase => phase.Name == TrialPhaseNames.ParserSlotWait).Sum(phase => phase.Seconds) ?? 0;
        }
        catch (JsonException) { return 0; }
    }

    /// <summary>One line: the total, then every phase over ten seconds and any residual of at least a second, largest first.</summary>
    public static string Line(double totalSeconds, IReadOnlyList<TrialPhase> phases, string? parsedAgain)
    {
        ArgumentNullException.ThrowIfNull(phases);
        var parts = phases.Where(phase => !TrialPhaseNames.IsPartOfAnother(phase.Name) &&
                (phase.Seconds > WorthNaming || (TrialPhaseNames.IsResidual(phase.Name) && Math.Round(phase.Seconds) >= 1)))
            .OrderByDescending(phase => phase.Seconds)
            .Select(phase => Label(phase.Name) + " " + Duration(phase.Seconds) +
                (phase.Name == TrialPhaseNames.ParseBefore && parsedAgain is not null
                    ? " (parsed again: " + parsedAgain + ")" : ""))
            .ToArray();
        var ceiling = phases.Select(phase => Queries.ParseRunLimits.ExtractCeilingNote(phase.Detail)).FirstOrDefault(note => note is not null);
        return "Took " + Duration(totalSeconds) + (parts.Length == 0 ? "" : ": " + string.Join(", ", parts)) +
            (ceiling is null ? "" : " (" + ceiling + ")");
    }

    private static DateTimeOffset Time(string utc) => DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture);

    private static string Label(string name) => name switch
    {
        TrialPhaseNames.ParseBefore => "before parse",
        TrialPhaseNames.ParseAfter => "after parse",
        TrialPhaseNames.NotNamed or TrialPhaseNames.Other => "not named",
        _ => name.Replace('-', ' '),
    };

    private static string Duration(double seconds)
    {
        var whole = (long)Math.Round(seconds);
        return whole < 60 ? $"{whole} s" : $"{whole / 60} min {whole % 60} s";
    }
}
