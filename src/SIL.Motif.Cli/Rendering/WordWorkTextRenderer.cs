using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Renders which grammar objects spent one word's parser work.</summary>
internal static class WordWorkTextRenderer
{
    public static string Render(WordWorkResponse response)
    {
        var text = new StringBuilder();
        Block(text, response);
        if (response.Lowercase is { } lower)
        {
            text.AppendLine();
            text.AppendLine("FieldWorks also parses the lowercase form, whose work is on top of the figures above.");
            Block(text, lower);
        }
        if (response.LowercaseFailure is { } failure) text.AppendLine("  " + failure);
        return text.ToString();
    }

    private static void Block(StringBuilder text, WordWorkResponse response)
    {
        text.AppendLine($"Parser work for {response.Word} against {response.TracedAgainst}");
        text.AppendLine($"  Limit: {response.WorkLimit}");
        text.AppendLine($"  Total: {response.ParserWork.ToString("N0", CultureInfo.InvariantCulture)} work" +
            (response.Stopped ? " (the parse stopped before it finished)" : string.Empty) +
            $"; in objects {response.AttributedWork.ToString("N0", CultureInfo.InvariantCulture)}, " +
            $"outside any object {response.UnattributedWork.ToString("N0", CultureInfo.InvariantCulture)}");
        foreach (var item in response.Objects)
        {
            var place = string.IsNullOrEmpty(item.Stratum) ? item.Direction : item.Stratum + ", " + item.Direction;
            text.AppendLine($"  {item.ShareOfWork.ToString("P1", CultureInfo.InvariantCulture),7}  " +
                $"{item.ParserWork.ToString("N0", CultureInfo.InvariantCulture),14}  {item.Name} [{item.Kind}:{(item.Id ?? item.ParserKey + " unmapped")}] " +
                $"({place}; tried {item.Attempts.ToString("N0", CultureInfo.InvariantCulture)}, " +
                $"produced {item.Outputs.ToString("N0", CultureInfo.InvariantCulture)})");
        }
        foreach (var note in response.Notes) text.AppendLine("  " + note);
    }
}
