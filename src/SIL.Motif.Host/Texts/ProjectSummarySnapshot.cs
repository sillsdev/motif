using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Texts;

/// <summary>Counts and exact word identities captured from one saved FieldWorks project.</summary>
public sealed record ProjectSummarySnapshot(
    int WordCount,
    int OccurrenceCount,
    int WordformCount,
    int LexemeCount,
    IReadOnlyList<string> Wordforms,
    IReadOnlyList<ProjectTextSummary> Texts)
{
    /// <summary>
    /// The Texts that are not evidence (<see cref="CountedTexts"/>), kept apart from <c>Texts</c> so that only a
    /// caller that names one reads it. Null when the project has none.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProjectTextSummary>? UncountedTexts { get; init; }

    /// <summary>The running words each spelling has in the counted Texts, keyed in NFD.</summary>
    public IReadOnlyDictionary<string, long> TokensByWord()
    {
        var tokens = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var text in Texts)
            foreach (var (word, count) in text.OccurrencesByWord)
            {
                var key = word.IsNormalized(System.Text.NormalizationForm.FormD)
                    ? word : word.Normalize(System.Text.NormalizationForm.FormD);
                tokens[key] = tokens.GetValueOrDefault(key) + count;
            }
        return tokens;
    }

    /// <summary>The running words each requested NFD spelling has in the counted Texts.</summary>
    public IReadOnlyDictionary<string, long> TokensForWords(IReadOnlySet<string> wordsFormD)
    {
        var tokens = new Dictionary<string, long>(wordsFormD.Count, StringComparer.Ordinal);
        if (wordsFormD.Count == 0) return tokens;
        foreach (var text in Texts)
            foreach (var (word, count) in text.OccurrencesByWord)
            {
                var key = word.IsNormalized(System.Text.NormalizationForm.FormD)
                    ? word : word.Normalize(System.Text.NormalizationForm.FormD);
                if (wordsFormD.Contains(key))
                    tokens[key] = tokens.GetValueOrDefault(key) + count;
            }
        return tokens;
    }

    /// <summary>Every Text of the project, for finding a Text a caller names by its id.</summary>
    public IEnumerable<ProjectTextSummary> EveryText() => Texts.Concat(UncountedTexts ?? []);

    /// <summary>How spellings in the non-default vernacular writing systems map back to wordform default spellings; null when the project has nothing to resolve.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScriptWordIndex? ScriptWords { get; init; }

    /// <summary>True when a multi-vernacular Baseline scanned its script words, distinguishing an empty index from a legacy Baseline summary.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ScriptWordsScanned { get; init; }

    /// <summary>The <see cref="ActiveParser"/> value for ParserParameters that cannot be read.</summary>
    public const string UnreadableParser = "unreadable";

    /// <summary>The parser FieldWorks runs, or <see cref="UnreadableParser"/>; null when the summary did not record it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveParser { get; init; }

    [System.Text.Json.Serialization.JsonRequired]
    public IReadOnlyDictionary<string, string?> WordWritingSystems { get; init; } = new Dictionary<string, string?>();

    [System.Text.Json.Serialization.JsonRequired]
    public IReadOnlyList<WritingSystemDisplay> WritingSystems { get; init; } = [];

    /// <summary>Stems not tagged with an inflection class where an affix is restricted by class; advice only.</summary>
    [System.Text.Json.Serialization.JsonRequired]
    public UntaggedStems StemsWithoutInflectionClass { get; init; } = UntaggedStems.None;

    /// <summary>
    /// The Text occurrences recorded in no corpus-writing-system spelling but in another vernacular writing system,
    /// by that writing system's tag. A Baseline stored before this field existed reads as empty.
    /// </summary>
    public IReadOnlyDictionary<string, int> OtherWritingSystemOccurrencesByTag { get; init; } =
        new Dictionary<string, int>();

    /// <summary>An empty summary for synthetic Baselines that have no readable project model.</summary>
    public static ProjectSummarySnapshot Empty { get; } = new(0, 0, 0, 0, [], []);
}

/// <summary>Word occurrences for one Text, keyed by the Text's exact FieldWorks identity.</summary>
public sealed record ProjectTextSummary(
    Guid TextId,
    string Title,
    int WordCount,
    int OccurrenceCount,
    IReadOnlyDictionary<string, int> OccurrencesByWord)
{
    /// <summary>Motif wrote this Text and it has lost the Genre "Motif"; it stays uncounted.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool GenreMissing { get; init; }

    /// <summary>The distinct spellings with an analysed occurrence in this captured Text.</summary>
    [System.Text.Json.Serialization.JsonRequired]
    public int InterlinearizedWordCount { get; init; }

    /// <summary>The analysed occurrences in this captured Text, each counted once regardless of spelling.</summary>
    [System.Text.Json.Serialization.JsonRequired]
    public int InterlinearizedOccurrenceCount { get; init; }

    /// <summary>The digit-only tokens in this Text, which Text Coverage leaves out and counts apart.</summary>
    [System.Text.Json.Serialization.JsonRequired]
    public int DigitOccurrenceCount { get; init; }

    /// <summary>The words in this Text recorded only in non-vernacular writing systems, counted apart.</summary>
    [System.Text.Json.Serialization.JsonRequired]
    public int OtherWritingSystemOccurrenceCount { get; init; }
}
