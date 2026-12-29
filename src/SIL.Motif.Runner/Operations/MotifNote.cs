using System.Globalization;
using SIL.LCModel;

namespace SIL.Motif.Runner.Operations;

/// <summary>The Note Motif writes beside a decision: its first line, then one <c>Name: value</c> line for each field.</summary>
public static class MotifNote
{
    /// <summary>The line that says Motif wrote the Note.</summary>
    public const string FirstLine = "Motif decision";

    /// <summary>How <c>When</c> is written.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The Note's fields, or null for a Note Motif did not write; the first line of each name counts.</summary>
    public static Func<string, string?>? Fields(string? note)
    {
        var lines = note?.Split('\n', '\u2028');
        if (lines is null || lines[0] != FirstLine) return null;
        return name => lines.FirstOrDefault(line => line.StartsWith(name + ": ", StringComparison.Ordinal))
            ?[(name.Length + 2)..];
    }

    /// <summary>A written time, or null when it is not one.</summary>
    public static DateTimeOffset? Time(string? text) => DateTimeOffset.TryParseExact(text, TimeFormat,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// <summary>Every Note of every Motif Text, of every Source, in the Genre or not, in the order of its paragraphs.</summary>
    public static IEnumerable<string> All(LcmCache cache) =>
        from text in cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
        where MotifGenre.Holds(text) || MotifGenre.Lost(text)
        from paragraph in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? []
        from segment in paragraph.SegmentsOS
        from note in segment.NotesOS
        from ws in note.Content.AvailableWritingSystemIds
        select note.Content.get_String(ws).Text;
}
