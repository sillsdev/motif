using System.Text;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>What stripping Texts from a private project copy removed.</summary>
public sealed record MotifTextStripResult(int StrippedTexts, IReadOnlyList<PublishCleaned> Cleaned);

/// <summary>An <c>--exclude-text</c> value matched no Text in the project.</summary>
public sealed class MotifTextExcludeNotFoundException(string entry)
    : Exception($"No Text matching '{entry}' exists in the project.")
{
    /// <summary>The <c>--exclude-text</c> value that matched no Text.</summary>
    public string Entry { get; } = entry;
}

/// <summary>
/// Strips Motif-written decision Texts (Genre "Motif" or lost Genre) by default, plus any Texts matched by
/// <c>--exclude-text</c> or all Texts when <c>--drop-texts</c> is set, from a private copy of a project.
/// No human-only guard runs here because only the copy is changed.
/// </summary>
public static class MotifTextStripper
{
    private const int PlaceLimit = 10;

    /// <summary>Strips the selected Texts from <paramref name="cache"/> and counts them by kind.</summary>
    /// <exception cref="MotifTextExcludeNotFoundException">An entry in <paramref name="excludeTexts"/> matched no Text.</exception>
    public static MotifTextStripResult Strip(LcmCache cache, IReadOnlyList<string>? excludeTexts, bool dropTexts)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var allTexts = cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
            .OrderBy(text => text.Guid)
            .ToArray();

        var motifIds = allTexts
            .Where(text => MotifGenre.Holds(text) || MotifGenre.Lost(text))
            .Select(text => text.Guid)
            .ToHashSet();

        var excludedIds = new HashSet<Guid>();
        foreach (var raw in excludeTexts ?? [])
        {
            var needle = raw.Trim();
            var matched = MatchTexts(allTexts, needle);
            if (matched.Length == 0)
                throw new MotifTextExcludeNotFoundException(needle);
            foreach (var text in matched)
                excludedIds.Add(text.Guid);
        }

        if (dropTexts)
            foreach (var text in allTexts)
                excludedIds.Add(text.Guid);

        var motifTargets = allTexts.Where(text => motifIds.Contains(text.Guid)).ToArray();
        var excludedTargets = allTexts.Where(text => excludedIds.Contains(text.Guid) && !motifIds.Contains(text.Guid)).ToArray();
        var allTargets = motifTargets.Concat(excludedTargets).ToArray();
        if (allTargets.Length == 0)
            return new MotifTextStripResult(0, []);

        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var remaining = allTargets.Select(text => text.Guid).ToHashSet();
            foreach (var text in allTargets)
            {
                remaining.Remove(text.Guid);
                TextDeletion.Of(cache, text, remaining).Execute(cache);
            }
        });

        var cleaned = new List<PublishCleaned>();
        if (motifTargets.Length > 0)
            cleaned.Add(new PublishCleaned("motif-text", motifTargets.Length,
                motifTargets.Take(PlaceLimit).Select(text => $"Text record {text.Guid}").ToList()));
        if (excludedTargets.Length > 0)
            cleaned.Add(new PublishCleaned("excluded-text", excludedTargets.Length,
                excludedTargets.Take(PlaceLimit).Select(text => $"Text record {text.Guid}").ToList()));
        return new MotifTextStripResult(allTargets.Length, cleaned);
    }

    private static IText[] MatchTexts(IText[] allTexts, string needle)
    {
        if (Guid.TryParse(needle, out var guid))
            return allTexts.Where(text => text.Guid == guid).ToArray();

        var normalized = needle.Normalize(NormalizationForm.FormC);
        return allTexts.Where(text => text.Name.AvailableWritingSystemIds.Any(ws =>
        {
            var name = text.Name.get_String(ws).Text;
            return name is not null &&
                string.Equals(name.Trim().Normalize(NormalizationForm.FormC), normalized, StringComparison.OrdinalIgnoreCase);
        })).ToArray();
    }
}
