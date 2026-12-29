using System.Text.Json;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Analysis rows PanGloss 0.57.0 wrote for a synthetic suffix applied more than once.</summary>
internal static class RepeatedSuffixRecording
{
    public const string Root = "00000000-0000-0000-0000-000000000032";
    public const string Suffix = "00000000-0000-0000-0000-000000000052";
    public const string RootForm = "00000000-0000-0000-0000-000000000031";
    public const string Da = "00000000-0000-0000-0000-000000000051";
    public const string T = "00000000-0000-0000-0000-000000000056";

    private static readonly string[] Rows =
    [
        """
        {"schema":"pangloss.parse-analysis","schemaVersion":1,"index":0,"word":"tatdada","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{"form":"00000000-0000-0000-0000-000000000031","msa":"00000000-0000-0000-0000-000000000032","inflType":null,"guessedString":null},{"form":"00000000-0000-0000-0000-000000000051","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null}],"morphSpans":{"morphemes":[{"item":0,"reason":null,"rule":null,"spans":[{"offsets":[0,3],"segments":[0,3],"text":"tat","wordRange":[0,3]}]},{"item":1,"reason":null,"rule":null,"spans":[{"offsets":[3,7],"segments":[3,7],"text":"dada","wordRange":[3,7]}]}],"segmentCount":7,"surface":"tatdada","unattributed":[]},"morphOccurrences":[{"form":"00000000-0000-0000-0000-000000000031","entry":"00000000-0000-0000-0000-000000000030","msa":"00000000-0000-0000-0000-000000000032","inflType":null,"guessedString":null,"application":0},{"form":"00000000-0000-0000-0000-000000000051","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":1},{"form":"00000000-0000-0000-0000-000000000051","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":2}]}],"unavailable":[]}
        """,
        """
        {"schema":"pangloss.parse-analysis","schemaVersion":1,"index":1,"word":"tatdadada","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{"form":"00000000-0000-0000-0000-000000000031","msa":"00000000-0000-0000-0000-000000000032","inflType":null,"guessedString":null},{"form":"00000000-0000-0000-0000-000000000051","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null}],"morphSpans":{"morphemes":[{"item":0,"reason":null,"rule":null,"spans":[{"offsets":[0,3],"segments":[0,3],"text":"tat","wordRange":[0,3]}]},{"item":1,"reason":null,"rule":null,"spans":[{"offsets":[3,9],"segments":[3,9],"text":"dadada","wordRange":[3,9]}]}],"segmentCount":9,"surface":"tatdadada","unattributed":[]},"morphOccurrences":[{"form":"00000000-0000-0000-0000-000000000031","entry":"00000000-0000-0000-0000-000000000030","msa":"00000000-0000-0000-0000-000000000032","inflType":null,"guessedString":null,"application":0},{"form":"00000000-0000-0000-0000-000000000051","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":1},{"form":"00000000-0000-0000-0000-000000000051","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":2},{"form":"00000000-0000-0000-0000-000000000051","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":3}]}],"unavailable":[]}
        """,
        """
        {"schema":"pangloss.parse-analysis","schemaVersion":1,"index":3,"word":"tatdat","elapsedMs":0,"capped":false,"timedOut":false,"invalidShape":false,"analyses":[{"morphs":[{"form":"00000000-0000-0000-0000-000000000031","msa":"00000000-0000-0000-0000-000000000032","inflType":null,"guessedString":null},{"form":"00000000-0000-0000-0000-000000000051","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null}],"morphSpans":{"morphemes":[{"item":0,"reason":null,"rule":null,"spans":[{"offsets":[0,3],"segments":[0,3],"text":"tat","wordRange":[0,3]}]},{"item":1,"reason":null,"rule":null,"spans":[{"offsets":[3,6],"segments":[3,6],"text":"dat","wordRange":[3,6]}]}],"segmentCount":6,"surface":"tatdat","unattributed":[]},"morphOccurrences":[{"form":"00000000-0000-0000-0000-000000000031","entry":"00000000-0000-0000-0000-000000000030","msa":"00000000-0000-0000-0000-000000000032","inflType":null,"guessedString":null,"application":0},{"form":"00000000-0000-0000-0000-000000000051","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":1},{"form":"00000000-0000-0000-0000-000000000056","entry":"00000000-0000-0000-0000-000000000050","msa":"00000000-0000-0000-0000-000000000052","inflType":null,"guessedString":null,"application":2}]}],"unavailable":[]}
        """,
    ];

    /// <summary>The row for <paramref name="word"/>, as the parser wrote it.</summary>
    public static string Of(string word) => Rows.Single(row => Word(row) == word) + "\n";

    private static string? Word(string row)
    {
        using var document = JsonDocument.Parse(row);
        return document.RootElement.GetProperty("word").GetString();
    }
}
