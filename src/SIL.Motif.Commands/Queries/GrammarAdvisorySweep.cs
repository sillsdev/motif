using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Runs the compose advisories over every object of a grammar, read-only, with the codes compose-batch uses, and adds
/// the orphan-environment advisory. They advise and never refuse, so they never change the check's outcome.
/// </summary>
internal static class GrammarAdvisorySweep
{
    internal static IReadOnlyList<GrammarCheckAdvisory> Run(LcmCache cache)
    {
        var advisories = new List<GrammarCheckAdvisory>();
        var environments = cache.LangProject.PhonologicalDataOA?.EnvironmentsOS.ToArray() ?? [];
        var phonemeCodes = PhonemeCodes(cache);
        foreach (var environment in environments.OrderBy(item => item.Guid))
        {
            var pattern = environment.StringRepresentation?.Text ?? string.Empty;
            var objects = new[] { new GrammarCheckAdvisoryObject(CanonicalId.FromGuid(environment.Guid).Value, pattern) };
            if (Intent(pattern, phonemeCodes) is { } intent)
            {
                if (ProposalCommands.SpellsWholeWord(intent))
                    advisories.Add(new GrammarCheckAdvisory(ComposeAdvisoryCodes.WholeWordEnvironment,
                        ProposalCommands.WholeWordEnvironmentMessage(pattern)) { Objects = objects });
                else if (ProposalCommands.SpellsLiteralStem(intent))
                    advisories.Add(new GrammarCheckAdvisory(ComposeAdvisoryCodes.LiteralStemEnvironment,
                        ProposalCommands.LiteralStemEnvironmentMessage(pattern)) { Objects = objects });
            }
            if (UnusedObjects.Referrers(environment).Count == 0)
                advisories.Add(new GrammarCheckAdvisory(GrammarCheckAdvisoryCodes.OrphanEnvironment,
                    $"Environment '{pattern}' is referenced by no allomorph. Delete it, or give it " +
                    "to the forms it was written for.") { Objects = objects });
        }
        foreach (var inflectionClass in cache.ServiceLocator.GetInstance<IMoInflClassRepository>().AllInstances()
                     .OrderBy(item => item.Guid))
        {
            if (ProposalCommands.StemCount(cache, inflectionClass) != 1) continue;
            var name = inflectionClass.Name.BestAnalysisAlternative.Text;
            advisories.Add(new GrammarCheckAdvisory(ComposeAdvisoryCodes.OneStemInflectionClass,
                ProposalCommands.OneStemInflectionClassMessage(name, "in this grammar"))
            {
                Objects = [new GrammarCheckAdvisoryObject(CanonicalId.FromGuid(inflectionClass.Guid).Value, name)],
            });
        }
        foreach (var hit in CompoundStemNameAdvisories.Find(cache))
            advisories.Add(new GrammarCheckAdvisory(ComposeAdvisoryCodes.CompoundNonHeadStemName,
                CompoundStemNameAdvisories.Message(hit)) { Objects = CompoundStemNameAdvisories.Objects(hit) });
        foreach (var hit in AllomorphBlockWarnings.FindAffixBlocks(cache))
            advisories.Add(new GrammarCheckAdvisory(GrammarCheckAdvisoryCodes.BlockedAllomorph, hit.Message)
            {
                Objects =
                [
                    new(CanonicalId.FromGuid(hit.Entry.Guid).Value, hit.Entry.HeadWord?.Text ?? string.Empty),
                    new(CanonicalId.FromGuid(hit.Blocker.Guid).Value, hit.BlockerText),
                    new(CanonicalId.FromGuid(hit.Blocked.Guid).Value, hit.BlockedText),
                ],
            });
        if (HomographWritingSystemAdvisory(cache) is { } homographWs)
            advisories.Add(homographWs);
        return advisories;
    }

    /// <summary>
    /// Warns when <c>LanguageProject.HomographWs</c> is empty or does not match any of the project's current vernacular
    /// writing systems, naming the current value, the default vernacular writing system, and the repair composer.
    /// </summary>
    internal static GrammarCheckAdvisory? HomographWritingSystemAdvisory(LcmCache cache)
    {
        var currentVernacular = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems;
        if (currentVernacular.Count == 0) return null;
        var configured = cache.LangProject.HomographWs ?? string.Empty;
        if (configured.Length > 0 &&
            currentVernacular.Any(system => string.Equals(system.Id, configured, StringComparison.Ordinal)))
            return null;
        var defaultVernacular = currentVernacular[0].Id;
        var currentLabel = configured.Length == 0
            ? "(unset)"
            : string.IsNullOrWhiteSpace(configured) ? $"whitespace ('{configured}')" : $"'{configured}'";
        var vernList = string.Join(", ", currentVernacular.Select(system => $"'{system.Id}'"));
        return new GrammarCheckAdvisory(GrammarCheckAdvisoryCodes.HomographWritingSystemMismatch,
            $"LanguageProject.HomographWs is {currentLabel}, which is not one of the project's current vernacular " +
            $"writing systems ({vernList}; default '{defaultVernacular}'). Setting citation forms in a different " +
            $"writing system makes FieldWorks assign spurious homograph numbers to unrelated entries. Repair with: " +
            $"compose-set-homograph-ws --intent '{{\"ws\":\"{defaultVernacular}\"}}'.")
        {
            Objects = [new GrammarCheckAdvisoryObject(CanonicalId.FromGuid(cache.LangProject.Guid).Value, configured)],
        };
    }

    private static HashSet<string> PhonemeCodes(LcmCache cache) =>
        cache.ServiceLocator.GetInstance<IPhPhonemeRepository>().AllInstances()
            .SelectMany(phoneme => phoneme.CodesOS)
            .Select(code => code.Representation.get_String(cache.DefaultVernWs)?.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.Trim())
            .ToHashSet(StringComparer.Ordinal);

    // "/ left _ right" as compose-batch's intent: # is a word boundary, letters are sounds.
    internal static JsonElement? Intent(string pattern, IReadOnlySet<string>? phonemeCodes = null)
    {
        var text = pattern.Trim();
        if (!text.StartsWith('/')) return null;
        var sides = text[1..].Split('_');
        if (sides.Length != 2) return null;
        List<Dictionary<string, string>> Items(string side)
        {
            var items = new List<Dictionary<string, string>>();
            foreach (var token in side.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (phonemeCodes is not null && phonemeCodes.Contains(token))
                {
                    items.Add(new Dictionary<string, string> { ["phoneme"] = token });
                    continue;
                }
                foreach (var r in token.EnumerateRunes())
                    items.Add(r.Value switch
                    {
                        '#' => new Dictionary<string, string> { ["boundary"] = "word" },
                        _ when System.Text.Rune.IsLetterOrDigit(r) || System.Text.Rune.GetUnicodeCategory(r) is
                            System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark
                            or System.Globalization.UnicodeCategory.EnclosingMark
                            or System.Globalization.UnicodeCategory.ModifierLetter or System.Globalization.UnicodeCategory.ModifierSymbol
                            => new Dictionary<string, string> { ["phoneme"] = r.ToString() },
                        _ => new Dictionary<string, string> { ["other"] = r.ToString() },
                    });
            }
            return items;
        }
        return JsonSerializer.SerializeToElement(new { left = Items(sides[0]), right = Items(sides[1]) });
    }
}
