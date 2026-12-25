using SIL.Harmony.Entities;
using System.Text.Json;
using SIL.Harmony.Core;
using SIL.ListCrdt;

namespace SIL.Motif.RecordStore;

public sealed class GenericRecord : IObjectBase<GenericRecord>
{
    public Guid Id { get; init; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string Kind { get; init; } = "lcm";
    public int ClassId { get; init; }
    public Guid? Owner { get; init; }
    public int OwningField { get; init; }
    private Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
    private HashSet<int>? dirtyLists;

    /// <summary>
    /// Field values indexed by field key; dirty list fields are materialized from <see cref="Lists"/> on read
    /// so a run of list inserts does not re-serialize the whole list after every item.
    /// </summary>
    public Dictionary<string, JsonElement> Values
    {
        get
        {
            if (Volatile.Read(ref dirtyLists) is { Count: > 0 }) MaterializeDirtyLists();
            return values;
        }
        set
        {
            lock (Lists)
            {
                values = value;
                Volatile.Write(ref dirtyLists, null);
            }
        }
    }

    public NativeProvenance? Provenance { get; init; }
    internal int OwnOrdinal { get; init; }
    internal byte IdentityFields { get; init; }
    internal JsonElement Layout { get; init; } = RecordInitialization.EmptyLayout;
    internal Dictionary<int, ListHistory> Lists { get; init; } = [];

    /// <summary>A stored snapshot not yet decoded; only the verified read's parallel decoder ever sees this placeholder.</summary>
    internal byte[]? Encoded { get; init; }

    /// <summary>The imported native member order for a list field, or null once a list operation has committed on it (the vector is then stale) or none was captured.</summary>
    internal System.Collections.Immutable.ImmutableArray<Guid>? ImportVector(int field) =>
        Lists.TryGetValue(field, out var history) && history.Ops.Count > 0 ? null
            : Provenance?.Vectors.TryGetValue(field, out var native) == true ? native : null;

    internal ListHistory HistoryFor(int field)
    {
        if (Lists.TryGetValue(field, out var history)) return history;
        history = new ListHistory();
        if (values.TryGetValue(field.ToString(System.Globalization.CultureInfo.InvariantCulture), out var value) &&
            value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) history.Initial.Add(item.GetGuid());
        Lists[field] = history;
        return history;
    }

    internal ListOutcome ApplyListOp(int field, ListOp operation, IReadOnlyDictionary<string, long>? seen = null)
    {
        var key = field.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (RecordInitialization.Type(this, key) < 25) return ListOutcome.Refused;
        var history = HistoryFor(field);
        var outcome = history.TryApply(operation, seen);
        if (outcome != ListOutcome.Applied) return outcome;
        lock (Lists)
        {
            var dirty = dirtyLists ?? [];
            dirty.Add(field);
            Volatile.Write(ref dirtyLists, dirty);
        }
        return outcome;
    }

    private void MaterializeDirtyLists()
    {
        lock (Lists)
        {
            if (dirtyLists is not { Count: > 0 } dirty) return;
            foreach (var field in dirty)
            {
                if (!Lists.TryGetValue(field, out var history)) continue;
                var key = field.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var distinct = RecordInitialization.Type(this, key) is 25 or 26;
                values[key] = JsonSerializer.SerializeToElement(history.Visible(distinct));
            }
            dirty.Clear();
            Volatile.Write(ref dirtyLists, null);
        }
    }

    // Deletion must go through an explicit usage-warning transaction, never Harmony's link cascade.
    public Guid[] GetReferences() => [];
    public void RemoveReference(Guid id, CommitBase commit) =>
        throw new InvalidOperationException("Referenced records require an explicit deletion transaction.");

    public IObjectBase Copy()
    {
        Dictionary<string, JsonElement> copiedValues;
        Dictionary<int, ListHistory> copiedLists;
        HashSet<int>? copiedDirty;
        lock (Lists)
        {
            copiedValues = new(values, StringComparer.Ordinal);
            copiedLists = Lists.ToDictionary(p => p.Key, p => p.Value.Clone());
            copiedDirty = dirtyLists is { Count: > 0 } ? new(dirtyLists) : null;
        }
        return new GenericRecord
        {
            Id = Id, DeletedAt = DeletedAt, Kind = Kind, ClassId = ClassId, Owner = Owner,
            OwningField = OwningField, values = copiedValues,
            OwnOrdinal = OwnOrdinal, IdentityFields = IdentityFields, Layout = Layout, Provenance = Provenance,
            Lists = copiedLists, dirtyLists = copiedDirty
        };
    }
}

/// <summary>
/// Ordered owning and reference sequences are list CRDT operations (SIL.ListCrdt). Policy: a list never loses an
/// item to a concurrent edit; a delete wins over a concurrent move; a move that loses its position register is kept
/// and <see cref="Conflicts"/> reports it only when the winning move's author had not received it (a true concurrent
/// conflict; a sequential supersession is not one); collections show a target once.
/// </summary>
public interface IRecordList
{
    IReadOnlyList<Guid> Read(GenericRecord record, int field);
    IReadOnlyList<ListConflict> Conflicts(GenericRecord record, int field);
    IReadOnlyList<ListCheckpointRow> CheckpointRows(GenericRecord record, int field);
}
