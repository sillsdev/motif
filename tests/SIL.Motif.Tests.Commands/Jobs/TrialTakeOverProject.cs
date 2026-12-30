using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;

namespace SIL.Motif.Tests.Jobs;

/// <summary>What a test reads from one finished Trial; it holds no reference into the project.</summary>
public sealed record TrialRead(
    string JobId, TrialTakenOver? TakenOver, IReadOnlyList<string> Answers, JsonElement Result);

/// <summary>
/// One project for a test class. Each test starts from a copy of a saved state of it, put back at the same
/// paths, so nothing a test writes reaches the next one and no test depends on which ran before it.
/// </summary>
public sealed class TrialTakeOverProject : IDisposable
{
    private readonly SavedStates _states;

    public TrialTakeOverProject(PristineProjectFixture pristine)
    {
        Project = new WalkthroughProject(pristine);
        _states = new SavedStates(Path.GetDirectoryName(Project.FwDataPath)!, Project.ManagedRoot);
    }

    public WalkthroughProject Project { get; }

    /// <summary>Returns to the state named, building it from the unprepared project the first time.</summary>
    internal T Restore<T>(string name, Func<T> build) where T : notnull => _states.Restore(name, build);

    /// <summary>Returns to the state named, building it from the current state the first time.</summary>
    internal Task<T> ContinueAsync<T>(string name, Func<Task<T>> build) where T : notnull =>
        _states.ContinueAsync(name, build);

    public void Dispose()
    {
        _states.Dispose();
        Project.Dispose();
    }
}
