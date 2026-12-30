using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using System.Text.Json;

namespace SIL.Motif.Tests.Jobs;

/// <summary>What a test reads from one finished Trial; it holds no reference into the project.</summary>
public sealed record TrialRead(
    string JobId, TrialTakenOver? TakenOver, IReadOnlyList<string> Answers, JsonElement Result) : IKeepsFolders
{
    IReadOnlyList<string> IKeepsFolders.Folders => [TrialScratchPath.ForJob(JobId)];
}

/// <summary>
/// One project for a test class. Each test starts from a saved state of its project folder and managed root, and
/// of the first Trial's project copy, put back at the same paths. Process memory, and the copies later Trials
/// leave, are not put back.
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
