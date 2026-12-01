using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.LCModel;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// Projects the project-level settings every parse reads but no lexical object holds: which vernacular writing system
/// is the default (the form the parser reads), the default vernacular's LDML character sets, the order of the current
/// vernacular and analysis writing systems, and the whole ParserParameters XML. Without them the Baseline digest
/// stays equal across a change that alters parses, and before-parse reuse serves a stale result.
/// </summary>
public static class ParseInputSnapshots
{
    public static ObjectSnapshot Snapshot(LcmCache cache, ILangProject project) =>
        new(CanonicalId.FromGuid(project.Guid), new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [SnapshotFields.LangProjectWritingSystemDefaultVernacular] = VernacularWritingSystems.Default(cache),
            [SnapshotFields.LangProjectWritingSystemDefaultVernacularCharacters] = DefaultVernacularCharacters(cache),
            [SnapshotFields.LangProjectWritingSystemCurrentOrder] = CurrentOrder(cache),
        });

    private static IReadOnlyDictionary<string, string> DefaultVernacularCharacters(LcmCache cache)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var ws = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.FirstOrDefault();
        if (ws is null) return result;
        foreach (var set in new[] { "main", "punctuation" })
        {
            var characters = ws.CharacterSets.TryGet(set, out var found)
                ? found.Characters.Select(c => c.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal)
                    .OrderBy(c => c, StringComparer.Ordinal).ToArray()
                : [];
            result[set] = string.Join(' ', characters);
        }
        return result;
    }

    private static IReadOnlyDictionary<string, string> CurrentOrder(LcmCache cache)
    {
        var systems = cache.ServiceLocator.WritingSystems;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["vernacular"] = string.Join(' ', systems.CurrentVernacularWritingSystems.Select(ws => ws.Id)),
            ["analysis"] = string.Join(' ', systems.CurrentAnalysisWritingSystems.Select(ws => ws.Id)),
        };
    }

    public static ObjectSnapshot Snapshot(LcmCache cache, IMoMorphData morphData)
    {
        _ = cache;
        var fields = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        if (!string.IsNullOrEmpty(morphData.ParserParameters))
            fields[SnapshotFields.MoMorphDataParserParameters] =
                new Dictionary<string, string> { ["value"] = morphData.ParserParameters };
        return new ObjectSnapshot(CanonicalId.FromGuid(morphData.Guid), fields);
    }
}
