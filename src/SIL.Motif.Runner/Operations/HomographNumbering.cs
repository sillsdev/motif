using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Reports the homograph numbers a lexeme-form or citation-form write changes. LibLCM itself renumbers the affected
/// homograph set when an entry gets or changes its lexeme or citation form, exactly as FieldWorks does
/// (<c>LexEntry.UpdateHomographs</c>), so Motif never sets a number; this only reads the numbers before and after so
/// the Dry Run can show them.
/// </summary>
internal sealed class HomographNumbering
{
    private readonly ILexEntry _entry;
    private readonly string? _newText;
    private readonly string? _beforeKey;
    private readonly string[] _beforeCandidateKeys;
    private readonly Dictionary<Guid, int> _before = [];

    private HomographNumbering(ILexEntry entry, string? newText)
    {
        _entry = entry;
        _newText = newText;
        _beforeKey = entry.HomographFormKey;
        _beforeCandidateKeys = CaptureCandidateKeys(entry, _beforeKey, newText);
    }

    private static string[] CaptureCandidateKeys(ILexEntry entry, string? beforeKey, string? newText)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        static void Add(HashSet<string> set, string? value)
        {
            if (!string.IsNullOrEmpty(value)) set.Add(value);
        }
        Add(keys, beforeKey);
        Add(keys, newText);
        // Snapshot "???" and lexeme-form buckets to avoid false 0 -> N diffs.
        Add(keys, "???");
        var homographWs = entry.Cache.LangProject.HomographWs;
        var wsHandle = string.IsNullOrEmpty(homographWs) ? 0 : entry.Cache.WritingSystemFactory.GetWsFromStr(homographWs);
        if (wsHandle > 0)
        {
            var lexeme = entry.LexemeFormOA?.Form.get_String(wsHandle)?.Text;
            Add(keys, lexeme);
            Add(keys, lexeme?.Trim('-', '=', '~', ' '));
        }
        if (!string.IsNullOrEmpty(newText))
            Add(keys, newText.Trim('-', '=', '~', ' '));
        return keys.ToArray();
    }

    /// <summary>Records the numbers of the entry and of every entry that shares its form now or will share the new form.</summary>
    /// <param name="entry">The entry whose lexeme form or citation form is about to be written.</param>
    /// <param name="newText">The form being written, or null when the write only removes or clears the form.</param>
    public static HomographNumbering Before(ILexEntry entry, string? newText)
    {
        var numbering = new HomographNumbering(entry, newText);
        numbering._before[entry.Guid] = entry.HomographNumber;
        foreach (var other in numbering.Candidates())
            numbering._before[other.Guid] = other.HomographNumber;
        return numbering;
    }

    private IEnumerable<ILexEntry> Candidates()
    {
        var repository = _entry.Cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var keys = _beforeCandidateKeys.Concat(new[] { _entry.HomographFormKey, _newText })
            .Where(key => !string.IsNullOrEmpty(key))
            .Distinct(StringComparer.Ordinal);
        return keys.SelectMany(key => repository.GetHomographs(key!)).Where(other => other.IsValidObject);
    }

    /// <summary>The Dry Run preview of every number that changed, or null when none did.</summary>
    public JsonElement? After()
    {
        var repository = _entry.Cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var changes = new List<(ILexEntry Entry, int Before, int After)>();
        var seen = new HashSet<Guid>();
        IEnumerable<ILexEntry> Check()
        {
            foreach (var other in Candidates().Prepend(_entry))
                yield return other;
            foreach (var guid in _before.Keys)
            {
                if (seen.Contains(guid)) continue;
                if (repository.TryGetObject(guid, out var previous) && previous.IsValidObject)
                    yield return previous;
            }
        }
        foreach (var other in Check())
        {
            if (!seen.Add(other.Guid)) continue;
            var before = _before.TryGetValue(other.Guid, out var known) ? known : 0;
            if (before != other.HomographNumber) changes.Add((other, before, other.HomographNumber));
        }
        if (changes.Count == 0) return null;
        var ordered = changes.OrderBy(change => change.After == 0 ? int.MaxValue : change.After)
            .ThenBy(change => change.Entry.Guid).ToArray();
        var form = string.IsNullOrEmpty(_entry.HomographFormKey) ? (_beforeKey ?? string.Empty) : _entry.HomographFormKey;
        return JsonSerializer.SerializeToElement(new
        {
            homographNumbers = ordered.Select(change => new
            {
                entry = CanonicalId.FromGuid(change.Entry.Guid).Value,
                form = change.Entry.HomographFormKey ?? string.Empty,
                before = change.Before,
                after = change.After,
                isThisEntry = change.Entry.Guid == _entry.Guid,
            }),
            summary = "Homograph numbers as FieldWorks assigns them for '" + form + "': " + string.Join("; ",
                ordered.Select(change =>
                {
                    var entryForm = change.Entry.HomographFormKey ?? string.Empty;
                    var label = change.Entry.Guid == _entry.Guid ? "this entry" : "existing entry " +
                        CanonicalId.FromGuid(change.Entry.Guid).Value;
                    if (!string.Equals(entryForm, form, StringComparison.Ordinal))
                        label += " ('" + entryForm + "')";
                    return label + " " +
                        change.Before.ToString(CultureInfo.InvariantCulture) + " -> " +
                        change.After.ToString(CultureInfo.InvariantCulture);
                })) + ".",
        });
    }
}
