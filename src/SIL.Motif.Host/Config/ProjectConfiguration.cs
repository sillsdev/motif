using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Host.Config;

/// <summary>
/// One declared Assessment scope: which words, which Assessor, what to collect, and the
/// per-word time and analysis-parser work limits (ADR 0020 decision 3).
/// </summary>
/// <remarks>
/// <c>Query</c> names which words a scope wants, in words a future query language will interpret; it is
/// not a <c>Selection</c> — the resolved word list belongs to an Assessment, not to a declaration that can
/// be edited after the fact. An empty <see cref="Collect"/> means the Assessor's own default for its kind,
/// because no default collection set is settled yet.
/// </remarks>
public sealed record AssessmentScopeConfiguration
{
    public const string DefaultName = "default";
    public const string DefaultQueryText = "all wordforms";
    public const string DefaultAssessorName = "pangloss";
    public static readonly ParserWorkLimit DefaultPerWordParserWorkLimit = ParserWorkLimit.Default;

    public static readonly TimeSpan DefaultPerWordLimit = TimeSpan.FromSeconds(1);

    public AssessmentScopeConfiguration(
        string name,
        string query,
        string assessor,
        IReadOnlyList<string> collect,
        TimeSpan perWordLimit,
        ParserWorkLimit? perWordParserWorkLimit = null)
    {
        Name = RequireNonBlank(name, nameof(name));
        Query = RequireNonBlank(query, nameof(query));
        Assessor = RequireNonBlank(assessor, nameof(assessor));
        ArgumentNullException.ThrowIfNull(collect);
        Collect = collect;
        if (perWordLimit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(perWordLimit), "A per-word limit must be positive.");
        PerWordLimit = perWordLimit;
        DeclaresParserWorkLimit = perWordParserWorkLimit is not null;
        PerWordParserWorkLimit = perWordParserWorkLimit ?? DefaultPerWordParserWorkLimit;
    }

    /// <summary>The scope's name, unique within a project's declarations.</summary>
    public string Name { get; }

    /// <summary>Which words the scope wants, in a future query language's terms.</summary>
    public string Query { get; }

    /// <summary>Which Assessor makes this scope's Assessments.</summary>
    public string Assessor { get; }

    /// <summary>Which kinds to collect; empty means the Assessor's own default.</summary>
    public IReadOnlyList<string> Collect { get; }

    /// <summary>The per-word time cap; differences annotate comparisons without blocking them.</summary>
    public TimeSpan PerWordLimit { get; }

    /// <summary>The per-word parser work limit, or an explicit request for none.</summary>
    public ParserWorkLimit PerWordParserWorkLimit { get; }

    /// <summary>Whether the limit was written down, by the scope or by the project, rather than left to the default.</summary>
    public bool DeclaresParserWorkLimit { get; private init; }

    /// <summary>This scope with <paramref name="limit"/> as its declared parser work limit.</summary>
    public AssessmentScopeConfiguration WithParserWorkLimit(ParserWorkLimit limit) =>
        new(Name, Query, Assessor, Collect, PerWordLimit, limit);

    /// <summary>The scope declared when a project names none of its own.</summary>
    public static AssessmentScopeConfiguration Default() => new(
        DefaultName, DefaultQueryText, DefaultAssessorName,
        Array.Empty<string>(), DefaultPerWordLimit);

    private static string RequireNonBlank(string value, string parameterName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A non-blank value is required.", parameterName)
            : value;
}

/// <summary>
/// A project's resolved Assessment configuration: its declared scopes, its regression policy, and whether
/// applying sweeps a Proposal's working artifacts (ADR 0020 decisions 3 and 5).
/// </summary>
/// <remarks>
/// Always fully resolved — every field is populated, whether from <c>&lt;project&gt;.motif.toml</c> or from
/// the documented defaults. A caller never has to ask which defaults applied; <see cref="Defaults"/> and
/// <see cref="ProjectConfigurationReader"/> are the only two ways one of these is produced.
/// </remarks>
public sealed record ProjectConfiguration
{
    public ProjectConfiguration(
        IReadOnlyList<AssessmentScopeConfiguration> scopes,
        bool gateOnRegression,
        IReadOnlyList<ReviewWordSetConfiguration>? reviewWordSets = null,
        GainGatePolicy? gainGate = null,
        IReadOnlyList<string>? parsimonyBlockOn = null,
        IReadOnlyList<string>? parsimonyFold = null,
        IReadOnlyList<string>? gateWordSets = null)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Count == 0)
            throw new ArgumentException("A configuration must declare at least one scope.", nameof(scopes));
        Scopes = scopes;
        GateOnRegression = gateOnRegression;
        ReviewWordSets = reviewWordSets ?? Array.Empty<ReviewWordSetConfiguration>();
        GainGate = gainGate ?? GainGatePolicy.Default;
        ParsimonyBlockOn = parsimonyBlockOn ?? Array.Empty<string>();
        ParsimonyFold = parsimonyFold ?? Array.Empty<string>();
        if (gateWordSets is not null && (gateWordSets.Count == 0 ||
            gateWordSets.Distinct(StringComparer.Ordinal).Count() != gateWordSets.Count ||
            gateWordSets.Except(ReviewWordSets.Select(set => set.Id), StringComparer.Ordinal).Any()))
            throw new ArgumentException("A gate requires distinct declared review word sets.", nameof(gateWordSets));
        GateWordSets = gateWordSets;
    }

    /// <summary>Every declared Assessment scope, at least one.</summary>
    public IReadOnlyList<AssessmentScopeConfiguration> Scopes { get; }

    /// <summary>
    /// The parser work limit the project declares under <c>[parser] work-limit</c>, or null when it declares none.
    /// A scope without a limit of its own takes it, and it outranks the saved Default Selection's limit.
    /// </summary>
    public ParserWorkLimit? ParserWorkLimit { get; init; }

    /// <summary>
    /// The parser work limit a Trial measures the words its first pass left unfinished under, from
    /// <c>[parser] second-pass-work-limit</c>; null when the project declares none, which means 10 times the first pass's limit.
    /// </summary>
    public ParserWorkLimit? SecondPassWorkLimit { get; init; }

    /// <summary>
    /// The whole time <c>query affected</c> and a Trial's Affected Set may take, in milliseconds, from <c>[parser] affected-budget-ms</c>;
    /// null when the project declares none, which means 30 minutes. A flag on the command outranks it.
    /// </summary>
    public int? AffectedBudgetMs { get; init; }

    /// <summary>
    /// The maximum number of words a run parses by default, from <c>[parser] max-words</c>; null when the project
    /// declares none, which means <see cref="MaxWordsLimit.DefaultCount"/>.
    /// </summary>
    public MaxWordsLimit? MaxWords { get; init; }

    /// <summary>The resolved <c>[parser] max-words</c> limit, defaulting to <see cref="MaxWordsLimit.Default"/>.</summary>
    public MaxWordsLimit EffectiveMaxWords => MaxWords ?? MaxWordsLimit.Default;

    /// <summary>
    /// Whether parses refuse a guessed root spelled like a listed stem, from <c>[parser] refuse-listed-stem-guesses</c>. Off by
    /// default. FieldWorks does not know the setting, and no Motif command writes it.
    /// </summary>
    public bool RefuseListedStemGuesses { get; init; }

    /// <summary>The longest <c>affected-budget-ms</c> (24 hours); a larger value is malformed.</summary>
    public const int AffectedBudgetMaximumMs = 24 * 60 * 60 * 1000;

    /// <summary>The share of parsed words that may newly gain a second Reading before the Trial raises doubled-word Alerts; 0 raises on any.</summary>
    public double DoubledSlop { get; init; } = DefaultDoubledSlop;

    /// <summary>The slop a project that declares none gets.</summary>
    public const double DefaultDoubledSlop = 0.01;

    /// <summary>
    /// Whether an agent may remove an unknown-author change (<c>[agents] may-remove-unknown-author</c>).
    /// Off by default. An agent never edits the [agents] section; only a person does (project copy and store restore carry the file but never switch it on).
    /// A person-staged change is never covered.
    /// </summary>
    public bool MayRemoveUnknownAuthor { get; init; }

    /// <summary>The words a Trial measures from outside its Affected Set, drawn by seed; 0 draws none. <c>[trial] canary</c>.</summary>
    public int TrialCanary { get; init; } = DefaultTrialCanary;

    /// <summary>The canary size a project that declares none gets.</summary>
    public const int DefaultTrialCanary = 200;

    /// <summary>How many backups of each kind (pre-upgrade, store, restore point) the project keeps, from <c>[retention] backups</c>.</summary>
    public int RetentionBackups { get; init; } = DefaultRetentionBackups;

    /// <summary>The backup count a project that declares none gets.</summary>
    public const int DefaultRetentionBackups = 2;

    /// <summary>Whether a regression blocks <c>apply</c> (ADR 0020 decision 5). Off by default.</summary>
    public bool GateOnRegression { get; }

    /// <summary>Named sets included in review Trials.</summary>
    public IReadOnlyList<ReviewWordSetConfiguration> ReviewWordSets { get; }

    /// <summary>Registered <c>[[review-word-set]]</c> ids omitted from <c>[gate] word-sets</c>, sorted ordinally.</summary>
    public IReadOnlyList<string> UnlistedWordSets =>
        ReviewWordSets
            .Select(set => set.Id)
            .Where(id => GateWordSets is null || !GateWordSets.Contains(id, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>The gain gate over attested gains per grammar object added; advisory by default.</summary>
    public GainGatePolicy GainGate { get; }

    /// <summary>Parsimony measure ids the project opted in to blocking on (ADR 0022); empty means advisory everywhere.</summary>
    public IReadOnlyList<string> ParsimonyBlockOn { get; }

    /// <summary>Orthographic fold rules for near-duplicate lexemes, each <c>from&gt;to</c> (ADR 0022); none by default, Cebuano sets <c>iy&gt;y</c>.</summary>
    public IReadOnlyList<string> ParsimonyFold { get; }

    /// <summary>Required review word sets; null means the project has not declared an autonomous gate.</summary>
    public IReadOnlyList<string>? GateWordSets { get; }

    /// <summary>The documented configuration for a project with no <c>.motif.toml</c>.</summary>
    public static ProjectConfiguration Defaults() => new(
        new[] { AssessmentScopeConfiguration.Default() },
        gateOnRegression: true);
}

/// <summary>Hands over a project path and receives a resolved configuration; a caller never sees TOML.</summary>
public interface IProjectConfigurationReader
{
    /// <summary>Reads and resolves <c>&lt;project&gt;.motif.toml</c>, or the documented defaults if absent.</summary>
    /// <exception cref="ProjectConfigurationException">The file is present and malformed, naming the line.</exception>
    ProjectConfiguration Read(ProjectLocator project);
}

/// <summary>The only production <see cref="IProjectConfigurationReader"/>: TOML on disk, resolved.</summary>
public sealed class ProjectConfigurationReader : IProjectConfigurationReader
{
    /// <summary>Derives the sibling <c>.motif.toml</c> path from a project data-file locator.</summary>
    public static string PathFor(ProjectLocator project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var directory = Path.GetDirectoryName(project.FullFwDataPath)!;
        var stem = Path.GetFileNameWithoutExtension(project.FullFwDataPath);
        return Path.Combine(directory, stem + ".motif.toml");
    }

    public ProjectConfiguration Read(ProjectLocator project)
    {
        var path = PathFor(project);
        return File.Exists(path)
            ? ProjectConfigurationFile.Parse(File.ReadAllText(path), path)
            : ProjectConfiguration.Defaults();
    }
}
