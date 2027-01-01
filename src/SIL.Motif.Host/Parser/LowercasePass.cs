using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Projection;

namespace SIL.Motif.Host.Parser;

/// <summary>The outcome of reading a project's lowercase rules: either resolved or explicitly unavailable.</summary>
public abstract record LowercasePassLookup
{
    private LowercasePassLookup() { }

    /// <summary>The project's casing rules were read (or no word could change under any ICU locale).</summary>
    public sealed record Resolved(LowercasePass Pass) : LowercasePassLookup;

    /// <summary>The project could not be opened to read its casing rules.</summary>
    public sealed record Unavailable(Exception Cause, string Reason) : LowercasePassLookup
    {
        /// <summary>Builds a concise reason matching the project-open sanitization used by reports (#2919).</summary>
        public static Unavailable From(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            // LibLCM's later lines tell a person which FieldWorks dialog button to click.
            var explained = exception is ProjectModelOlderException or ProjectWritingSystemsUnavailableException;
            var cause = explained ? exception.Message : exception.Message.Split('\n')[0];
            var reason = $"{cause.TrimEnd('.', ' ', '\r')}." + exception switch
            {
                ProjectModelOlderException => "",
                ProjectWritingSystemsUnavailableException => " Then run this command again.",
                _ => " Check that FieldWorks opens this project, then run this command again.",
            };
            return new Unavailable(exception, reason);
        }
    }
}

/// <summary>
/// FieldWorks' lowercase second pass, which lives here in the host layer and never in the parser (ADR 0019).
/// </summary>
/// <remarks>
/// <para>
/// Every word is parsed as written. When the whole word's lowercase form differs, that form is parsed too, even
/// when the original parsed. Its readings belong to the lowercase wordform as a row of its own, never merged into
/// the original's. The lowercase form comes from the default vernacular writing system's ICU casing
/// (<see cref="CaseFunctions"/>, the case alias before the ICU locale), never from <c>ToLower</c> or Unicode case
/// folding, so Turkish and Azeri dotted and dotless I lowercase as ICU says.
/// </para>
/// <para>
/// Both parse costs are real work, so a caller that sums parse steps over its rows already counts the pass.
/// </para>
/// </remarks>
public sealed class LowercasePass
{
    private static readonly object CacheGate = new();
    private static (string Key, LowercasePass Pass)? _lastProject;

    private readonly CaseFunctions? _casing;
    internal string? WritingSystemId { get; }
    internal string? ProfileProjectPath { get; }

    /// <summary>The ICU locale used for casing, including the writing system's case alias when one is set.</summary>
    public string? CasingLocale => _casing?.IcuLocale;

    private LowercasePass(CoreWritingSystemDefinition? writingSystem, string? profileProjectPath = null)
    {
        _casing = writingSystem is null ? null : new CaseFunctions(writingSystem);
        WritingSystemId = writingSystem?.Id;
        ProfileProjectPath = profileProjectPath;
    }

    /// <summary>A pass that never adds a word.</summary>
    public static LowercasePass None { get; } = new(null);

    /// <summary>The pass for one writing system's casing.</summary>
    public static LowercasePass For(CoreWritingSystemDefinition writingSystem)
    {
        ArgumentNullException.ThrowIfNull(writingSystem);
        FwDataProjectLoader.Init();
        return new LowercasePass(writingSystem);
    }

    /// <summary>The pass for a language tag, or for <c>und</c> when the tag is absent or invalid.</summary>
    public static LowercasePass ForTag(string? tag)
    {
        // Reading a tag needs SLDR, and a command that opened no project has not started it.
        FwDataProjectLoader.Init();
        var id = tag is not null && SIL.WritingSystems.IetfLanguageTag.IsValid(tag) ? tag : "und";
        return For(new CoreWritingSystemDefinition(id));
    }

    /// <summary>The pass for an open project's default vernacular writing system, so no second load is needed.</summary>
    public static LowercasePass ForCache(SIL.LCModel.LcmCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return new(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem, cache.ProjectId.Path);
    }

    /// <summary>Uses the exact project writing system, or the default when the case has none.</summary>
    public static LowercasePass ForCache(SIL.LCModel.LcmCache cache, string? writingSystemId,
        string? profileProjectPath = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (writingSystemId is null)
            return new(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem,
                profileProjectPath ?? cache.ProjectId.Path);
        var handle = cache.WritingSystemFactory.GetWsFromStr(writingSystemId);
        var writingSystem = handle == 0 ? null : cache.ServiceLocator.WritingSystemManager.Get(handle);
        return writingSystem is null
            ? throw new InvalidOperationException($"Writing system '{writingSystemId}' is not in the captured project.")
            : new LowercasePass(writingSystem, profileProjectPath ?? cache.ProjectId.Path);
    }

    /// <summary>
    /// Reads the pass for the project's default vernacular writing system, returning <see cref="LowercasePassLookup.Unavailable"/>
    /// instead of silently falling back to <see cref="None"/> when the project cannot be opened. The last project read is kept,
    /// keyed by path, size and write time, because Try a Word asks for every word it traces.
    /// </summary>
    public static LowercasePassLookup TryForProject(string fwDataPath) => TryOpen(fwDataPath, ownCopy: false);

    /// <summary>
    /// As <see cref="TryForProject"/>, for a copy Motif made (a stored Baseline, a Trial's source), which may carry an older
    /// model and is upgraded in place like any scratch.
    /// </summary>
    public static LowercasePassLookup TryForOwnCopy(string fwDataPath) => TryOpen(fwDataPath, ownCopy: true);

    private static LowercasePassLookup TryOpen(string fwDataPath, bool ownCopy)
    {
        ArgumentException.ThrowIfNullOrEmpty(fwDataPath);
        try
        {
            return new LowercasePassLookup.Resolved(Load(fwDataPath, ownCopy));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return LowercasePassLookup.Unavailable.From(exception);
        }
    }

    /// <summary>
    /// Lowercase forms by the project's casing, for an answer that would be wrong without them. The project is opened at
    /// most once, and only for a word that could change. A failure to open is thrown at that word and every later one,
    /// without trying again.
    /// </summary>
    public static Func<string, string?> LowercaseByProject(string fwDataPath)
    {
        var pass = new Lazy<LowercasePass>(() => Load(fwDataPath, ownCopy: false));
        return word => MayChange(word) ? pass.Value.LowercaseOf(word) : null;
    }

    private static LowercasePass Load(string fwDataPath, bool ownCopy)
    {
        var info = new FileInfo(fwDataPath);
        if (!info.Exists) throw new FileNotFoundException($"The project file '{info.Name}' is missing.", info.FullName);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        lock (CacheGate)
            if (_lastProject is { } last && last.Key == key) return last.Pass;
        LowercasePass pass;
        var loader = new FwDataProjectLoader();
        if (ownCopy)
        {
            using var scratch = ScratchCopies.Lend("lowercase-pass", fwDataPath);
            using var baselineLease = PanGloss.AssessmentRunLock.AcquireForBaseline(fwDataPath);
            using var cache = new ScratchCacheFactory(loader).CreateFromFileCopy(fwDataPath, scratch.Path);
            pass = new LowercasePass(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem);
        }
        else
        {
            using var cache = loader.LoadLiveReadCache(fwDataPath);
            pass = new LowercasePass(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem);
        }
        lock (CacheGate) _lastProject = (key, pass);
        return pass;
    }

    /// <summary>
    /// The pass for <paramref name="fwDataPath"/>, opened only when some word could change. ASCII lowercase,
    /// digits and punctuation lowercase to themselves in every ICU locale, so a list of those never opens the project.
    /// </summary>
    public static LowercasePassLookup TryForProjectIfNeeded(string fwDataPath, IEnumerable<string> words) =>
        words.Any(MayChange) ? TryForProject(fwDataPath) : new LowercasePassLookup.Resolved(None);

    /// <summary>As <see cref="TryForProjectIfNeeded"/>, for a copy Motif made.</summary>
    public static LowercasePassLookup TryForOwnCopyIfNeeded(string fwDataPath, IEnumerable<string> words) =>
        words.Any(MayChange) ? TryForOwnCopy(fwDataPath) : new LowercasePassLookup.Resolved(None);

    private static bool MayChange(string word) => word.Any(ch => ch >= 0x80 || char.IsAsciiLetterUpper(ch));

    /// <summary>The whole word in lowercase, or <c>null</c> when that is the word itself and no second parse is due.</summary>
    public string? LowercaseOf(string word)
    {
        if (_casing is null || word.Length == 0) return null;
        var lower = _casing.ToLower(word);
        return string.Equals(lower, word, StringComparison.Ordinal) ? null : lower;
    }

    /// <summary>
    /// The answers that decide what a word does, as FieldWorks reads it (ADR 0019): its own, and, when that does not
    /// parse, its lowercase form's. <c>Lowered</c> is null when the word's own answer parses, when it has no lowercase
    /// form, or when that form has no answer.
    /// </summary>
    public (T? Own, T? Lowered) AnswersFor<T>(string word, Func<string, T?> read, Func<T, bool> parses) where T : class =>
        AnswersFor(word, LowercaseOf, read, parses);

    /// <summary>The same rule for a caller that holds each word's lowercase form itself, as stored rows do.</summary>
    public static (T? Own, T? Lowered) AnswersFor<T>(
        string word, Func<string, string?> lowercaseOf, Func<string, T?> read, Func<T, bool> parses) where T : class
    {
        var own = read(word);
        if (own is not null && parses(own)) return (own, null);
        return (own, lowercaseOf(word) is { } lower ? read(lower) : null);
    }

    /// <summary>
    /// <paramref name="words"/> in their order, then each lowercase form that is not already in the list. A lowercase
    /// form shared by several words, or already asked for, is parsed once. The returned map names, for each appended
    /// form, the first word it came from.
    /// </summary>
    public (IReadOnlyList<string> Words, IReadOnlyDictionary<string, string> LowercaseOf) Expand(
        IReadOnlyList<string> words)
    {
        var asked = new HashSet<string>(words, StringComparer.Ordinal);
        var all = new List<string>(words);
        var origin = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            if (LowercaseOf(word) is not { } lower || !asked.Add(lower)) continue;
            all.Add(lower);
            origin[lower] = word;
        }
        return (all, origin);
    }
}
