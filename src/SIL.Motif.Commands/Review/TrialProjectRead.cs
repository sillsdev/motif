using SIL.Motif.Host.Gdr;
using SIL.LCModel;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The project reads that the parts of one Trial read share: one load of the Baseline, one decision whether the saved
/// project is that Baseline, and what people and the assistant have said about the words, read once. A project saved
/// while the scope is open changes nothing in it: an unchanged project is answered from the Baseline's own copy, and a
/// changed one from a single copy of the saved files. Outside such a scope every read opens a copy of its own.
/// </summary>
internal sealed class TrialProjectRead : IDisposable
{
    private static readonly AsyncLocal<TrialProjectRead?> CurrentRead = new();
    private readonly TrialProjectRead? _outer;
    private readonly BaselineReadScope _load;
    private BaselineRecord? _baseline;
    private bool? _savedIsBaseline;
    private AnalysisOpinionSet? _opinions;
    private IReadOnlyDictionary<string, ProjectDisposition>? _dispositions;
    private (GuidePatternMatcher? Patterns, bool Failed)? _patterns;

    private TrialProjectRead()
    {
        _outer = CurrentRead.Value;
        _load = BaselineReadScope.Begin();
        CurrentRead.Value = _outer ?? this;
    }

    internal static TrialProjectRead? Current => CurrentRead.Value;

    /// <summary>The Guide sections read ahead from a saved project that is not the Baseline, or null.</summary>
    internal GuideSectionsAffected? GuideSections { get; private set; }

    internal static TrialProjectRead Begin() => new();

    /// <summary>The Baseline that was current when this read first asked, or null when there is none.</summary>
    internal BaselineRecord? Baseline(MotifDatabase database) =>
        _baseline ??= new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(database.Project));

    /// <summary>The Baseline at <paramref name="fwDataPath"/>, through the shared load when a scope is open.</summary>
    internal static BaselineReadLease OpenBaseline(string fwDataPath) => Current is null
        ? new BaselineReadLease(BaselineReadCache.Open(fwDataPath), owned: true)
        : BaselineReadScope.Open(fwDataPath);

    /// <summary>The approved ambiguity patterns, loaded once.</summary>
    internal (GuidePatternMatcher? Patterns, bool Failed) Patterns(MotifDatabase database, string projectKey) =>
        _patterns ??= AmbiguityPatternCover.Load(database, projectKey, Baseline(database));

    /// <summary>
    /// <see cref="Patterns"/> for a caller that goes on to work without the project: a saved project that is the Baseline
    /// gives its opinions from the same load, which is then released.
    /// </summary>
    internal (GuidePatternMatcher? Patterns, bool Failed) PatternsThenRelease(MotifDatabase database, string projectKey)
    {
        var loaded = Patterns(database, projectKey);
        if (!loaded.Failed && SavedIsBaseline(database, database.Project))
        {
            try { Opinions(database, database.Project); }
            // The read that needs the opinions meets the same failure and reports it.
            catch (Exception exception) when (exception is not OperationCanceledException) { }
        }
        BaselineReadScope.ReleaseActiveCache();
        return loaded;
    }

    /// <summary>What the project held about each word when this read first asked.</summary>
    internal AnalysisOpinionSet Opinions(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            if (_opinions is null)
                (_opinions, _dispositions) = ReadSaved(database, project,
                    cache => (AnalysisOpinionSet.Read(cache), ProjectDispositions.Read(cache)));
            return _opinions;
        }
        // The Alerts say why they are not raised with this message.
        catch (ProjectSavingException) { throw new IOException("FieldWorks is saving the project. Try again in a moment."); }
    }

    /// <summary>The word dispositions the saved project held when this read first asked.</summary>
    internal IReadOnlyDictionary<string, ProjectDisposition> Dispositions(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            if (_dispositions is null)
                (_opinions, _dispositions) = ReadSaved(database, project,
                    cache => (AnalysisOpinionSet.Read(cache), ProjectDispositions.Read(cache)));
            return _dispositions;
        }
        catch (ProjectSavingException) { throw new IOException("FieldWorks is saving the project. Try again in a moment."); }
    }

    /// <summary>
    /// Reads the saved project as it stood when this read first asked: the shared Baseline load when the two are the same,
    /// otherwise a checked copy of its saved files, made after that load is released. No other read through the scope may
    /// be in progress.
    /// </summary>
    internal T ReadSaved<T>(MotifDatabase database, ProjectLocator project, Func<LcmCache, T> read)
    {
        if (SavedIsBaseline(database, project))
        {
            using var lease = BaselineReadScope.Open(Baseline(database)!.FwDataPath);
            return read(lease.Cache);
        }
        BaselineReadScope.ReleaseActiveCache();
        return ProjectReadCache.ReadSaved(project, (_, cache) => read(cache));
    }

    /// <summary>
    /// For a saved project that is not the Baseline, reads the opinions and the Guide sections from one copy of it, before
    /// anything loads the Baseline, so that each of the two projects is loaded once. A read that fails here is made again,
    /// and reported, where its result is used.
    /// </summary>
    internal void ReadAheadOfTheBaseline(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        if (SavedIsBaseline(database, project)) return;
        try
        {
            GuideSections = ReadSaved(database, project, cache =>
            {
                _opinions = AnalysisOpinionSet.Read(cache);
                _dispositions = ProjectDispositions.Read(cache);
                return ProposalGuideSections.Of(database, cache, proposalId, includeAll: false);
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
    }

    private bool SavedIsBaseline(MotifDatabase database, ProjectLocator project) =>
        _savedIsBaseline ??= Baseline(database) is { } baseline &&
            SavedProjectReader.IsBaseline(project, baseline, CancellationToken.None);

    public void Dispose()
    {
        _load.Dispose();
        CurrentRead.Value = _outer;
    }
}
