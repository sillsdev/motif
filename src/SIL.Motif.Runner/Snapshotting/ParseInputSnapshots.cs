using System.Collections.Generic;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.LCModel;

namespace SIL.Motif.Runner.Snapshotting;

/// <summary>
/// Projects the project-level settings every parse reads but no lexical object holds: which vernacular writing system
/// is the default (the form the parser reads) and the whole ParserParameters XML. Without them the Baseline digest
/// stays equal across a change that alters parses, and before-parse reuse serves a stale result.
/// </summary>
public static class ParseInputSnapshots
{
    public static ObjectSnapshot Snapshot(LcmCache cache, ILangProject project) =>
        new(CanonicalId.FromGuid(project.Guid), new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            [SnapshotFields.LangProjectWritingSystemDefaultVernacular] = VernacularWritingSystems.Default(cache),
        });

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
