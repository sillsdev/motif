using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Stops a writing system from becoming the default when the parser would then fail to build its inventory from it: a phoneme
/// with no code there that something other than an environment string uses, a phoneme with no code in any writing system,
/// or two phonemes (or a phoneme and a boundary marker) whose codes are equal after NFD. Each offender is listed with
/// the verb that fixes it. A phoneme whose only users are environment strings is allowed through, because
/// <c>compose-rewrite-environments</c> needs the new writing system to be the default before it can drop the code;
/// the warning names the retire step instead.
/// </summary>
/// <summary>The refusal of a default switch whose phoneme codes the parser could not build an inventory from.</summary>
internal sealed class SetDefaultVernacularRefusal(string code, string message, IReadOnlyDictionary<string, string> facts)
    : ProposalRefusalException(code, FailureReason.Refused, message, facts);

public static class SetDefaultVernacularPreflight
{
    /// <summary>Refusal code: a phoneme has no code in the new default.</summary>
    public const string NoCode = RefusalCodes.WsSetDefaultPhonemeNoCode;

    /// <summary>Refusal code: two phonemes share a code in the new default after NFD.</summary>
    public const string Collision = RefusalCodes.WsSetDefaultCodeCollision;

    /// <summary>The offenders in <paramref name="tag"/>, or an empty list when the switch is safe for the phoneme inventory.</summary>
    public static IReadOnlyList<string> Offenders(LcmCache cache, string tag, out IReadOnlyList<string> envOnly)
    {
        envOnly = [];
        if (!cache.ServiceLocator.WritingSystemManager.TryGet(tag, out var definition)) return [];
        var current = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.FirstOrDefault();
        if (current is not null && string.Equals(current.Id, tag, StringComparison.Ordinal)) return [];
        var set = cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.FirstOrDefault();
        if (set is null) return [];
        var ws = definition.Handle;
        var offenders = new List<string>();
        var allowed = new List<string>();

        foreach (var phoneme in set.PhonemesOC)
        {
            if (Codes(phoneme, ws).Any()) continue;
            var label = Label(phoneme);
            var used = PhonemeUsers.References(cache, phoneme);
            if (used.Count == 0 && PhonemeUsers.EnvironmentStrings(cache, phoneme).Count == 0)
                offenders.Add($"no-code {label}: nothing uses it; next compose-retire-phoneme, or compose-merge-phoneme into the phoneme it is a spelling of");
            else if (used.Count > 0)
                offenders.Add($"no-code {label}: used by {string.Join(", ", used.Take(3).Select(user => $"{user.Kind} {user.Id}"))}" +
                    (used.Count > 3 ? $" and {used.Count - 3} more" : "") +
                    $"; next forms transduce --kinds phoneme-code or compose-edit-phoneme to give it a {tag} code, or compose-merge-phoneme into another phoneme");
            else allowed.Add($"{label} has no {tag} code and only environment strings use it; after the switch drop its code with compose-rewrite-environments, then compose-retire-phoneme. {RetireBlockers(cache, phoneme)}");
        }

        // A code the converter left identical to the old one is a phoneme still spelled in the old script.
        var old = current?.Handle;
        if (old is not null)
            foreach (var phoneme in set.PhonemesOC)
            {
                var kept = phoneme.CodesOS.Select(code => (Old: code.Representation.get_String(old.Value).Text, New: code.Representation.get_String(ws).Text))
                    .Where(pair => !string.IsNullOrEmpty(pair.New) && pair.New == pair.Old).Select(pair => pair.New).ToArray();
                if (kept.Length > 0)
                    allowed.Add($"{Label(phoneme)} has the same code in both writing systems ({string.Join(", ", kept.Select(code => $"'{code}'"))}), so it is still spelled in the old script; " +
                        $"if it should go, leave it no {tag} code, then compose-retire-phoneme. {RetireBlockers(cache, phoneme)}");
            }

        var owners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var unit in set.PhonemesOC.Cast<IPhTerminalUnit>().Concat(set.BoundaryMarkersOC))
            foreach (var spelling in Codes(unit, ws).Distinct(StringComparer.Ordinal))
            {
                if (!owners.TryGetValue(spelling, out var holders)) owners[spelling] = holders = [];
                holders.Add(unit is IPhPhoneme phoneme ? Label(phoneme) : "boundary " + unit.Guid);
            }
        foreach (var (spelling, holders) in owners.Where(entry => entry.Value.Count > 1).OrderBy(entry => entry.Key, StringComparer.Ordinal))
            offenders.Add($"collision '{spelling}': {string.Join(" and ", holders)}; next compose-merge-phoneme if they are one sound, " +
                "or compose-edit-phoneme to respell one");
        envOnly = allowed;
        return offenders;
    }

    /// <summary>Throws the refusal naming every offender, or returns when the switch is safe.</summary>
    public static void Require(LcmCache cache, string tag)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var offenders = Offenders(cache, tag, out _);
        if (offenders.Count == 0) return;
        var name = offenders.Any(offender => offender.StartsWith("collision", StringComparison.Ordinal)) ? Collision : NoCode;
        var message = new StringBuilder($"{offenders.Count} phoneme code problem(s) would stop the parser from building its inventory from '{tag}'. " +
            "Fix each, then stage compose-set-default-vernacular again (forms transduce and the fixes may sit earlier in this Draft):");
        foreach (var offender in offenders) message.Append(Environment.NewLine).Append("  ").Append(offender);
        throw new SetDefaultVernacularRefusal(name, message.ToString(),
            new Dictionary<string, string> { ["writingSystem"] = tag, ["offenders"] = offenders.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) });
    }

    /// <summary>What compose-retire-phoneme would refuse on: every user of the phoneme, by kind with ids.</summary>
    private static string RetireBlockers(LcmCache cache, IPhPhoneme phoneme)
    {
        var users = PhonemeUsers.References(cache, phoneme).Concat(PhonemeUsers.EnvironmentStrings(cache, phoneme))
            .DistinctBy(user => (user.Kind, user.Id)).ToArray();
        if (users.Length == 0) return "Nothing uses it, so it can be retired.";
        var groups = users.GroupBy(user => user.Kind).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Count()} {group.Key} ({string.Join(", ", group.Take(5).Select(user => user.Id))}{(group.Count() > 5 ? ", ..." : "")})");
        return $"compose-retire-phoneme refuses while {users.Length} users remain: {string.Join("; ", groups)}.";
    }

    private static IEnumerable<string> Codes(IPhTerminalUnit unit, int ws) => unit.CodesOS
        .Select(code => code.Representation.get_String(ws).Text)
        .Where(text => !string.IsNullOrEmpty(text))
        .Select(text => text!.Replace("◌", string.Empty).Normalize(System.Text.NormalizationForm.FormD))
        .Where(text => text.Length > 0);

    private static string Label(IPhPhoneme phoneme)
    {
        var name = phoneme.Name.BestAnalysisAlternative;
        var text = name.Length > 0 && name.Text != "***" ? name.Text
            : phoneme.CodesOS.Select(code => code.Representation.BestVernacularAlternative.Text).FirstOrDefault(code => !string.IsNullOrEmpty(code) && code != "***") ?? "unnamed";
        return $"phoneme {SoundSystemAuthoring.Id(phoneme).Value} ({text})";
    }
}
