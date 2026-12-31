using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;

namespace SIL.Motif.Runner.Composers;

/// <summary>A project's entries and the pending ones by lexeme form, kept while many new entries are checked.</summary>
/// <remarks>
/// Whoever changes the project while keeping one calls <see cref="Changed"/> when every lexeme form it changed belongs to
/// an entry it names, and <see cref="Reset"/> otherwise.
/// </remarks>
public sealed class EntryLookup
{
    private readonly Dictionary<int, Dictionary<string, HashSet<ILexEntry>>> _byWritingSystem = new();
    private readonly Dictionary<string, List<PendingEntry>> _pendingByForm = new(StringComparer.Ordinal);
    private LcmCache? _cache;
    private IReadOnlyList<PendingEntry>? _pending;
    private int _pendingRead;

    /// <summary>Forgets the project's entries, so the next check reads them all again.</summary>
    public void Reset()
    {
        _cache = null;
        _byWritingSystem.Clear();
    }

    /// <summary>Indexes again the entry that is, or owns, each of the changed objects.</summary>
    public void Changed(LcmCache cache, IEnumerable<Guid> objects)
    {
        // Another project was checked in between, possibly one since closed.
        if (!ReferenceEquals(_cache, cache))
        {
            Reset();
            return;
        }
        var repository = _cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var id in objects)
        {
            if (!repository.TryGetObject(id, out var found)) continue;
            if ((found as ILexEntry ?? found.OwnerOfClass<ILexEntry>()) is not { } entry) continue;
            foreach (var (ws, byForm) in _byWritingSystem) Add(byForm, ws, entry);
        }
    }

    /// <summary>The entries that may have this normalized lexeme form; the caller still compares each.</summary>
    internal IEnumerable<ILexEntry> Entries(LcmCache cache, int ws, string form)
    {
        if (!ReferenceEquals(_cache, cache))
        {
            _byWritingSystem.Clear();
            _cache = cache;
        }
        if (!_byWritingSystem.TryGetValue(ws, out var byForm))
        {
            _byWritingSystem[ws] = byForm = new Dictionary<string, HashSet<ILexEntry>>(StringComparer.Ordinal);
            foreach (var entry in cache.LangProject.LexDbOA.Entries) Add(byForm, ws, entry);
        }
        return byForm.TryGetValue(form, out var entries) ? entries.Where(entry => entry.IsValidObject) : [];
    }

    /// <summary>The pending entries with this normalized form, in the list's order; the list may only grow.</summary>
    internal IReadOnlyList<PendingEntry> Pending(IReadOnlyList<PendingEntry> pending, string form)
    {
        if (!ReferenceEquals(_pending, pending))
        {
            _pendingByForm.Clear();
            _pending = pending;
            _pendingRead = 0;
        }
        for (; _pendingRead < pending.Count; _pendingRead++)
        {
            var key = pending[_pendingRead].Form.Normalize(NormalizationForm.FormC);
            if (!_pendingByForm.TryGetValue(key, out var list)) _pendingByForm[key] = list = [];
            list.Add(pending[_pendingRead]);
        }
        return _pendingByForm.TryGetValue(form, out var matching) ? matching : [];
    }

    private static void Add(Dictionary<string, HashSet<ILexEntry>> byForm, int ws, ILexEntry entry)
    {
        if (entry.LexemeFormOA?.Form.get_String(ws).Text is not { } text) return;
        var form = text.Normalize(NormalizationForm.FormC);
        if (!byForm.TryGetValue(form, out var entries)) byForm[form] = entries = [];
        entries.Add(entry);
    }
}
