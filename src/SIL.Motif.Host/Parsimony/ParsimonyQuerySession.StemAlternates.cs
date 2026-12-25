using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Parsimony;

/// <summary>Input read for the two stem-alternate parsimony measures.</summary>
internal sealed record StemAlternatesInput(
    IReadOnlyList<StemAlternateEntryFact> Entries,
    IReadOnlyDictionary<string, StemNameFact> StemNames,
    IReadOnlySet<string> ExternalAllomorphReferrers,
    IReadOnlySet<string> StemNamesRequiredByAffixes,
    bool HasAnalysisEvidence,
    bool HasStatementReferenceTable,
    bool HasMsaStemNameTable,
    bool HasCompleteRegionTables);

/// <summary>One lexical entry and all of its authored allomorphs (including abstract and empty-form rows).</summary>
internal sealed record StemAlternateEntryFact(
    string EntryGuid,
    IReadOnlyList<StemAllomorphFact> Allomorphs);

/// <summary>One authored allomorph row with the fields needed for stem-alternate comparisons.</summary>
internal sealed record StemAllomorphFact(
    string Guid,
    string EntryGuid,
    int Ordinal,
    string FormClass,
    string MorphType,
    bool IsAbstract,
    string? StemNameGuid,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Forms,
    IReadOnlyList<string> PhoneEnvironments,
    IReadOnlyList<string> InflectionClasses);

/// <summary>One authored <c>MoStemName</c> with its declared non-empty region count and parsed region trees.</summary>
internal sealed record StemNameFact(
    string Guid,
    string Name,
    int NonEmptyRegionCount,
    IReadOnlyList<StemFeatureNodeFact> Regions);

/// <summary>One node of a feature-structure region tree; <see cref="IsComplete"/> is false if a cycle or unknown shape was encountered.</summary>
internal sealed record StemFeatureNodeFact(
    IReadOnlyList<StemFeatureAssignmentFact> Assignments,
    bool IsComplete = true);

/// <summary>One feature assignment inside a region tree.</summary>
internal sealed record StemFeatureAssignmentFact(
    string FeatureGuid,
    string Kind,
    string? ValueGuid,
    StemFeatureNodeFact? Child);

public sealed partial class ParsimonyQuerySession
{
    /// <summary>
    /// Reads all authored allomorphs (including abstract and empty-form rows so the entry's last-ordinal lexeme
    /// form is identified accurately) with phone environments, inflection classes, and stem-name labels.
    /// </summary>
    internal StemAlternatesInput ReadSameShapeStemNameInput()
    {
        RequireSections("allomorphs", "environments");
        var entries = ReadStemAlternateEntries();
        var stemNames = ReadStemNameLabelsOnly();
        return new StemAlternatesInput(entries, stemNames,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            HasAnalysisEvidence: false,
            HasStatementReferenceTable: false,
            HasMsaStemNameTable: false,
            HasCompleteRegionTables: false);
    }

    /// <summary>
    /// Reads all authored allomorphs, full <c>MoStemName.Regions</c> feature-structure trees, and all external
    /// allomorph and stem-name referrers from grammar facts and (when attached) analysis evidence.
    /// </summary>
    internal StemAlternatesInput ReadLexemeEqualStemNameInput()
    {
        RequireSections([.. StatementReferenceSections, "features"]);
        var entries = ReadStemAlternateEntries();
        var hasCompleteRegionTables = HasTable("facts", "stem_name") &&
            HasTable("facts", "stem_name_region") &&
            HasTable("facts", "feature_assignment");
        var stemNames = hasCompleteRegionTables
            ? ReadStemNamesWithRegions()
            : new Dictionary<string, StemNameFact>(StringComparer.Ordinal);
        var hasStatementRef = HasTable("facts", "statement_reference");
        var hasMsaStemName = HasTable("facts", "msa_stem_name");
        var referrers = ReadExternalAllomorphReferrers(hasStatementRef);
        var affixStemNames = hasMsaStemName
            ? ReadStemNamesRequiredByAffixes()
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new StemAlternatesInput(entries, stemNames, referrers, affixStemNames,
            HasEvidence, hasStatementRef, hasMsaStemName, hasCompleteRegionTables);
    }

    private IReadOnlyList<StemAlternateEntryFact> ReadStemAlternateEntries()
    {
        var builders = new Dictionary<string, StemAllomorphBuilder>(StringComparer.Ordinal);
        using (var command = NewCommand())
        {
            command.CommandText = """
                SELECT a.guid, a.entry_guid, a.ordinal, a.form_class, a.morph_type, a.is_abstract,
                       a.stem_name_guid, f.writing_system, f.ordinal, f.form
                FROM facts.allomorph AS a
                LEFT JOIN facts.allomorph_form AS f ON f.allomorph_guid=a.guid
                ORDER BY a.entry_guid, a.ordinal, a.guid, f.writing_system, f.ordinal;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var guid = reader.GetString(0);
                if (!builders.TryGetValue(guid, out var builder))
                {
                    var stemName = reader.IsDBNull(6) ? null : reader.GetString(6);
                    if (stemName is { Length: 0 }) stemName = null;
                    builder = new StemAllomorphBuilder(guid, reader.GetString(1), reader.GetInt32(2),
                        reader.GetString(3), reader.GetString(4), reader.GetInt32(5) != 0, stemName);
                    builders.Add(guid, builder);
                }
                if (!reader.IsDBNull(7))
                    builder.AddForm(reader.GetString(7), reader.GetInt32(8), reader.GetString(9));
            }
        }
        using (var command = NewCommand())
        {
            command.CommandText = """
                SELECT e.allomorph_guid, e.environment_guid
                FROM facts.allomorph_environment AS e
                WHERE e.role='phone'
                ORDER BY e.allomorph_guid, e.ordinal;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (builders.TryGetValue(reader.GetString(0), out var builder))
                    builder.PhoneEnvironments.Add(reader.GetString(1));
        }
        if (HasTable("facts", "allomorph_gate"))
        {
            using var command = NewCommand();
            command.CommandText = """
                SELECT allomorph_guid, target_guid
                FROM facts.allomorph_gate
                WHERE gate_kind='inflection_class' AND target_guid IS NOT NULL
                ORDER BY allomorph_guid, ordinal;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (builders.TryGetValue(reader.GetString(0), out var builder))
                    builder.InflectionClasses.Add(reader.GetString(1));
        }
        return Array.AsReadOnly(builders.Values
            .GroupBy(item => item.EntryGuid, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new StemAlternateEntryFact(group.Key,
                Array.AsReadOnly(group.Select(item => item.Build())
                    .OrderBy(item => item.Ordinal)
                    .ThenBy(item => item.Guid, StringComparer.Ordinal)
                    .ToArray())))
            .ToArray());
    }

    private IReadOnlyDictionary<string, StemNameFact> ReadStemNameLabelsOnly()
    {
        var result = new Dictionary<string, StemNameFact>(StringComparer.Ordinal);
        if (!HasTable("facts", "stem_name")) return result;
        using var command = NewCommand();
        command.CommandText = "SELECT guid, name, abbreviation, nonempty_region_count FROM facts.stem_name;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var guid = reader.GetString(0);
            var name = reader.GetString(1);
            var abbrev = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var label = !string.IsNullOrWhiteSpace(name) ? name : abbrev;
            result[guid] = new StemNameFact(guid, label, reader.GetInt32(3), []);
        }
        return result;
    }

    private IReadOnlyDictionary<string, StemNameFact> ReadStemNamesWithRegions()
    {
        var result = new Dictionary<string, StemNameFact>(StringComparer.Ordinal);
        if (!HasTable("facts", "stem_name")) return result;
        var metadata = new List<(string Guid, string Label, int NonEmptyRegionCount)>();
        using (var command = NewCommand())
        {
            command.CommandText = "SELECT guid, name, abbreviation, nonempty_region_count FROM facts.stem_name;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(1);
                var abbrev = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                metadata.Add((reader.GetString(0), !string.IsNullOrWhiteSpace(name) ? name : abbrev,
                    reader.GetInt32(3)));
            }
        }
        var regionIdsByStemName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        if (HasTable("facts", "stem_name_region"))
        {
            using var command = NewCommand();
            command.CommandText = """
                SELECT stem_name_guid, fs_id
                FROM facts.stem_name_region
                ORDER BY stem_name_guid, ordinal;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var stemNameGuid = reader.GetString(0);
                if (!regionIdsByStemName.TryGetValue(stemNameGuid, out var list))
                    regionIdsByStemName[stemNameGuid] = list = [];
                list.Add(reader.GetInt32(1));
            }
        }
        var assignments = new Dictionary<int, List<(string Feature, string Kind, string? ValueGuid, int? ChildFsId)>>();
        if (HasTable("facts", "feature_assignment"))
        {
            using var command = NewCommand();
            command.CommandText = """
                SELECT fs_id, feature_guid, value_kind, value_guid, child_fs_id
                FROM facts.feature_assignment
                ORDER BY fs_id, ordinal;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var fsId = reader.GetInt32(0);
                if (!assignments.TryGetValue(fsId, out var list))
                    assignments[fsId] = list = [];
                list.Add((reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4)));
            }
        }
        foreach (var (guid, label, nonEmptyCount) in metadata)
        {
            var regions = new List<StemFeatureNodeFact>();
            if (regionIdsByStemName.TryGetValue(guid, out var fsIds))
                foreach (var fsId in fsIds)
                    regions.Add(BuildFeatureNode(fsId, assignments, []));
            result[guid] = new StemNameFact(guid, label, nonEmptyCount, Array.AsReadOnly(regions.ToArray()));
        }
        return result;
    }

    private static StemFeatureNodeFact BuildFeatureNode(int fsId,
        Dictionary<int, List<(string Feature, string Kind, string? ValueGuid, int? ChildFsId)>> assignments,
        HashSet<int> visiting)
    {
        if (!visiting.Add(fsId)) return new StemFeatureNodeFact([], IsComplete: false);
        try
        {
            if (!assignments.TryGetValue(fsId, out var rows)) return new StemFeatureNodeFact([]);
            var items = new List<StemFeatureAssignmentFact>(rows.Count);
            foreach (var row in rows)
            {
                if (row.Kind == "closed" && row.ValueGuid is not null)
                    items.Add(new StemFeatureAssignmentFact(row.Feature, "closed", row.ValueGuid, null));
                else if (row.Kind == "complex" && row.ChildFsId is { } childId)
                {
                    var child = BuildFeatureNode(childId, assignments, visiting);
                    if (!child.IsComplete) return new StemFeatureNodeFact([], IsComplete: false);
                    items.Add(new StemFeatureAssignmentFact(row.Feature, "complex", null, child));
                }
                else
                    return new StemFeatureNodeFact([], IsComplete: false);
            }
            return new StemFeatureNodeFact(Array.AsReadOnly(items.ToArray()));
        }
        finally
        {
            visiting.Remove(fsId);
        }
    }

    private HashSet<string> ReadExternalAllomorphReferrers(bool hasStatementRef)
    {
        var referrers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = NewCommand())
        {
            command.CommandText = """
                SELECT primary_guid FROM facts.adhoc_prohibition WHERE target_kind='allomorph'
                UNION
                SELECT target_guid FROM facts.adhoc_other WHERE target_kind='allomorph';
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read()) referrers.Add(reader.GetString(0));
        }
        if (hasStatementRef)
        {
            using var command = NewCommand();
            command.CommandText = "SELECT DISTINCT target_guid FROM facts.statement_reference WHERE target_kind='allomorph';";
            using var reader = command.ExecuteReader();
            while (reader.Read()) referrers.Add(reader.GetString(0));
        }
        if (HasEvidence)
        {
            using var command = NewCommand();
            command.CommandText = "SELECT DISTINCT morph_guid FROM evidence.analysis_morphs WHERE morph_guid IS NOT NULL;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) referrers.Add(reader.GetString(0));
        }
        return referrers;
    }

    private HashSet<string> ReadStemNamesRequiredByAffixes()
    {
        var stemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = NewCommand();
        command.CommandText = "SELECT DISTINCT stem_name_guid FROM facts.msa_stem_name WHERE role='from_stem_name';";
        using var reader = command.ExecuteReader();
        while (reader.Read()) stemNames.Add(reader.GetString(0));
        return stemNames;
    }

    private bool HasTable(string schema, string table)
    {
        using var command = NewCommand();
        command.CommandText = $"SELECT 1 FROM {schema}.sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", table);
        return command.ExecuteScalar() is not null;
    }

    private sealed class StemAllomorphBuilder(string guid, string entryGuid, int ordinal, string formClass,
        string morphType, bool isAbstract, string? stemNameGuid)
    {
        private readonly SortedDictionary<string, SortedDictionary<int, string>> _forms =
            new(StringComparer.Ordinal);

        public string Guid { get; } = guid;
        public string EntryGuid { get; } = entryGuid;
        public int Ordinal { get; } = ordinal;
        public string FormClass { get; } = formClass;
        public string MorphType { get; } = morphType;
        public bool IsAbstract { get; } = isAbstract;
        public string? StemNameGuid { get; } = stemNameGuid;
        public List<string> PhoneEnvironments { get; } = [];
        public HashSet<string> InflectionClasses { get; } = new(StringComparer.Ordinal);

        public void AddForm(string writingSystem, int index, string form)
        {
            if (!_forms.TryGetValue(writingSystem, out var values))
                _forms.Add(writingSystem, values = new SortedDictionary<int, string>());
            values.Add(index, form);
        }

        public StemAllomorphFact Build()
        {
            var forms = new SortedDictionary<string, IReadOnlyList<string>>(
                _forms.ToDictionary(pair => pair.Key,
                    pair => (IReadOnlyList<string>)Array.AsReadOnly(pair.Value.Values.ToArray()),
                    StringComparer.Ordinal),
                StringComparer.Ordinal);
            return new StemAllomorphFact(Guid, EntryGuid, Ordinal, FormClass, MorphType, IsAbstract, StemNameGuid,
                forms, Array.AsReadOnly(PhoneEnvironments.ToArray()),
                Array.AsReadOnly(InflectionClasses.Order(StringComparer.Ordinal).ToArray()));
        }
    }
}
