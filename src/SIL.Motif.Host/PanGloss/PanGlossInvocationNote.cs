using System.Diagnostics;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.Assess;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// What one launch learns about its own process (argv, working directory, input digests, exit code), filled in by the
/// launch and turned into a <see cref="PanGlossInvocation"/> with the outcome by the one runner that records it.
/// </summary>
internal sealed class PanGlossInvocationNote
{
    /// <summary>The largest file whose contents are digested; a bigger one records its size only.</summary>
    internal const long DigestByteLimit = 256L * 1024 * 1024;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    internal DateTime StartedUtc { get; } = DateTime.UtcNow;
    internal IReadOnlyList<string> Argv { get; private set; } = [];
    internal string WorkingDirectory { get; private set; } = string.Empty;
    internal IReadOnlyList<PanGlossInvocationInput> Inputs { get; private set; } = [];
    internal string? Version { get; set; }
    internal int? ExitCode { get; set; }

    /// <summary>Records the command line and digests every argument that names an existing file, before the process can change anything.</summary>
    internal void Started(ProcessStartInfo startInfo)
    {
        Argv = new[] { startInfo.FileName }.Concat(startInfo.ArgumentList)
            .Select(item => item.Length <= PanGlossInvocationStore.MaximumArgumentCharacters
                ? item : item[..PanGlossInvocationStore.MaximumArgumentCharacters] + "...")
            .ToArray();
        WorkingDirectory = string.IsNullOrEmpty(startInfo.WorkingDirectory) ? Directory.GetCurrentDirectory() : startInfo.WorkingDirectory;
        var inputs = new List<PanGlossInvocationInput>();
        foreach (var argument in startInfo.ArgumentList.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (argument.Length == 0 || argument[0] == '-' || !File.Exists(argument)) continue;
                var info = new FileInfo(argument);
                inputs.Add(new PanGlossInvocationInput(info.FullName, info.Length,
                    info.Length <= DigestByteLimit ? BatchInvocationEvidence.DigestFile(info.FullName) : null));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        Inputs = inputs;
    }

    /// <summary>Turns what the launch saw and how it ended into the record the store keeps.</summary>
    internal PanGlossInvocation ToRecord(string label, PanGlossRequest request, PanGlossOutcome outcome)
    {
        var (status, stop) = outcome switch
        {
            PanGlossOutcome.Completed => ("completed", (string?)null),
            PanGlossOutcome.TimedOut => ("timed-out", "deadline"),
            PanGlossOutcome.MemoryLimit => ("memory-limit", "cap"),
            PanGlossOutcome.Cancelled => ("cancelled", "cancelled"),
            PanGlossOutcome.Refused => ("refused", "failure"),
            PanGlossOutcome.Incomplete => ("incomplete", "failure"),
            _ => ("unavailable", "failure"),
        };
        var detail = outcome is PanGlossOutcome.Completed ? null : outcome.Message;
        if (detail is { Length: > 500 }) detail = detail[..500] + "...";
        return new PanGlossInvocation(0, label, request.Subcommand, Argv, WorkingDirectory, Inputs, Version,
            StartedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Math.Round(_clock.Elapsed.TotalSeconds, 3), ExitCode ?? (outcome as PanGlossOutcome.Refused)?.ExitCode,
            status, stop, detail, (request as PanGlossRequest.Screen)?.KeptScratch);
    }
}
