using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Gdr;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// The stamp of a Guide section's claim parts: the hash of the text under its How it works, Exceptions and Decisions headings,
/// folded for case, spacing and punctuation, so a typo fix or a reworded example leaves it alone and a changed claim does not.
/// A part runs to the next heading of the same or a higher level, so text under a sub-heading belongs to it. The value is tagged
/// with the algorithm (<see cref="GuidePatternBlock.HashTag"/>), so a changed algorithm never reads as a changed claim.
/// </summary>
public static class GuideClaimStamp
{
    private static readonly string[] ClaimHeadings = [GdrTemplate.HowItWorks, GdrTemplate.Exceptions, GdrTemplate.Decisions];

    /// <summary>The stamp of <paramref name="section"/> now: <c>c1:</c> and 16 lower-case hex digits.</summary>
    public static string Of(ICmPossibility section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var claim = new StringBuilder();
        var claimLevel = 0;
        foreach (var paragraph in section.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
        {
            var text = paragraph.Contents?.Text ?? "";
            var level = GdrSyncChecker.HeadingLevel(paragraph.StyleName);
            if (level > 0)
            {
                var heading = Fold(text);
                if (ClaimHeadings.Any(claimed => heading.StartsWith(Fold(claimed), StringComparison.Ordinal)))
                {
                    claimLevel = level;
                    claim.Append(heading).Append('\n');
                    continue;
                }
                if (claimLevel > 0 && level <= claimLevel) claimLevel = 0;
                else if (claimLevel > 0) claim.Append(heading).Append('\n');
                continue;
            }
            if (claimLevel > 0) claim.Append(Fold(text)).Append('\n');
        }
        return Tagged(claim.ToString());
    }

    /// <summary>The tagged hash of <paramref name="text"/>: the tag, a colon and the first 16 hex digits of its SHA-256.</summary>
    internal static string Tagged(string text) =>
        GuidePatternBlock.HashTag + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    // Letters, digits and combining marks, lower case, in NFC; marks are part of a letter in Tamil and Devanagari.
    internal static string Fold(string text)
    {
        var folded = new StringBuilder();
        foreach (var rune in text.Normalize(NormalizationForm.FormC).EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                folded.Append(Rune.ToLowerInvariant(rune).ToString());
        return folded.ToString();
    }
}
