namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// The one way a <c>pangloss</c> process is started. The interface exists so a command or Assessor can be
/// exercised without a process; <see cref="PanGlossInvoker"/> is the implementation that really launches one.
/// </summary>
public interface IPanGlossInvoker
{
    /// <summary>Whether this invoker could not locate the parser executable.</summary>
    bool ExecutableMissing => false;

    /// <summary>Whether this invoker's parses refuse a guess spelled like a listed stem.</summary>
    bool RefusesListedStemGuesses => false;

    /// <summary>
    /// The key that names the parser in saved answers (<see cref="ListedStemGuesses.ParserKey"/>), or null when unavailable.
    /// </summary>
    string? ExecutableSha256 => null;

    /// <summary>The full path to the parser executable, or null when unavailable.</summary>
    string? ExecutablePath => null;

    /// <summary>Reads the parser executable's version without starting a batch, or null when unavailable.</summary>
    string? ReadExecutableVersion() => null;

    /// <summary>
    /// Runs one request after machine-queue admission, inside the machine's job object, under
    /// <paramref name="wallClockCap"/> or the request's default when null. Never throws for anything the
    /// parser did; a batch without a per-word time limit has no wall-clock deadline and remains cancellable, and
    /// a batch with one has the default deadline plus that limit for each of its words.
    /// <paramref name="label"/> names the work in the queue's diagnostics.
    /// </summary>
    Task<PanGlossOutcome> RunAsync(
        PanGlossRequest request, string label, CancellationToken cancellationToken, TimeSpan? wallClockCap = null);

    /// <summary>
    /// Runs requests one after another and stops at the first outcome that is not <see cref="PanGlossOutcome.Completed"/>.
    /// An invoker that queues for a machine slot overrides this to wait for the slot once for all of them.
    /// </summary>
    async Task<IReadOnlyList<PanGlossOutcome>> RunAllAsync(
        IReadOnlyList<(PanGlossRequest Request, string Label)> requests, CancellationToken cancellationToken)
    {
        var outcomes = new List<PanGlossOutcome>();
        foreach (var (request, label) in requests)
        {
            var outcome = await RunAsync(request, label, cancellationToken).ConfigureAwait(false);
            outcomes.Add(outcome);
            if (outcome is not PanGlossOutcome.Completed) break;
        }
        return outcomes;
    }
}
