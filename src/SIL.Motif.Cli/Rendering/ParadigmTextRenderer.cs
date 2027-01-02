using System;
using System.Linq;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Renders a <see cref="ParadigmTableResponse"/> as plain text.</summary>
internal static class ParadigmTextRenderer
{
    public static string Render(ParadigmTableResponse response)
    {
        var text = new StringBuilder();
        var header = string.IsNullOrEmpty(response.Category)
            ? $"{response.Headword} ({response.LemmaId})"
            : $"{response.Headword} [{response.Category}] ({response.LemmaId})";
        text.AppendLine(header);
        text.AppendLine($"Source: {response.Source} at {response.At}; {response.CellCount} cell(s), {response.FormCount} form(s).");

        if (response.Cells.Count == 0)
        {
            text.AppendLine("No matching analyses found.");
        }
        else
        {
            var width = response.Cells.Max(cell => cell.Cell.Length);
            foreach (var cell in response.Cells)
            {
                var forms = string.Join(", ", cell.Forms);
                text.Append("  ").Append(cell.Cell.PadRight(width)).Append("  ").AppendLine(forms);
            }
        }

        if (response.Comparison is { } comparison)
        {
            text.AppendLine(
                $"Comparison: {comparison.Matched} matched, {comparison.Mismatched.Count} mismatched, " +
                $"{comparison.Unexpected.Count} unexpected, {comparison.Missing.Count} missing.");
            foreach (var item in comparison.Mismatched)
                text.AppendLine($"  mismatch    {item.Cell}: observed '{item.ObservedForm}' ({item.Opinion}), expected {string.Join(" / ", item.ExpectedForms)}");
            foreach (var item in comparison.Unexpected)
                text.AppendLine($"  unexpected  {item.Cell}: '{item.ObservedForm}' ({item.Opinion})");
            foreach (var item in comparison.Missing)
                text.AppendLine($"  missing     {item.Cell}: expected {string.Join(" / ", item.ExpectedForms)}");
        }

        if (response.UnresolvedMorphCount is > 0)
            text.AppendLine($"Warning: {response.UnresolvedMorphCount} morph reference(s) in this Assessment did not resolve in {response.At}.");

        if (response.Out is { } receipt)
            text.AppendLine($"Wrote {receipt.Rows} cell(s) to {receipt.Path} ({receipt.Sha256}).");

        return text.ToString();
    }
}
