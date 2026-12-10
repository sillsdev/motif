using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>The operation that adds a Grammar Guide part or section (ADR 0005 decision 1).</summary>
public static class GdrSectionOperationKinds
{
    /// <summary>
    /// Adds a Guide item: {id, title, ws, parent?, after?}. The target is the language project; the entity is the new item.
    /// <c>id</c> is its permanent <c>GDR-n</c> number, <c>title</c> its Name in <c>ws</c>, <c>parent</c> the item it goes
    /// under (the top of the list when absent) and <c>after</c> the sibling it follows (the end when absent).
    /// The "Grammar Guide" list is created when the project has none.
    /// </summary>
    public const string Create = "guide/section/create";

    /// <summary>
    /// Moves a Guide item with its subtree: {from, parent?, after?, before?}. The target is the item; its number and
    /// identity do not change. <c>from</c> is the canonical id of the parent it is expected to leave ("" for the top of the
    /// list), so a move staged against an older shape is refused at Apply. <c>parent</c> is the new parent (the top of the
    /// list when absent); <c>after</c> or <c>before</c> names the new sibling it follows or precedes (last when neither).
    /// </summary>
    public const string Move = "guide/section/move";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, GdrSectionCreateHandler.Instance);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.GuideSections, false);
        OperationKindRegistry.Register(Move);
        OperationHandlerRegistry.Register(Move, GdrSectionMoveHandler.Instance);
        OperationSlotRegistry.RegisterScalar(Move, "guide/section/parent");
    }
#pragma warning restore CA2255
}

/// <summary>Finds the Grammar Guide list and numbers new sections, for the code that composes and applies them.</summary>
public static class GdrSectionSupport
{
    /// <summary>The name of the custom possibility list that holds the Guide.</summary>
    public const string ListName = "Grammar Guide";

    /// <summary>The name the list had before; it is read, never written.</summary>
    public const string OldListName = "Grammar Design Records";

    private static readonly Regex Number = new(@"^GDR-(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool Named(ICmPossibilityList list, string name) =>
        list.Name.AvailableWritingSystemIds.Any(ws => NameMatches(list.Name.get_String(ws).Text, name));

    /// <summary>
    /// True when <paramref name="text"/> is <paramref name="baseName"/>, or the base name followed only by digits: the name the Send/Receive
    /// repair (liblcm <c>CustomListNameFixer</c>) gives the second list of one name, "Grammar Guide1". It appends the number with no
    /// separator, so "Grammar Guide 2" and "Grammar Guidebook" are other lists.
    /// </summary>
    public static bool NameMatches(string? text, string baseName) =>
        text is not null && text.StartsWith(baseName, StringComparison.Ordinal) && text.Skip(baseName.Length).All(char.IsAsciiDigit);

    /// <summary>
    /// The canonical order of lists that carry one name (#1411): earliest <c>DateCreated</c>, ties by guid ordinal. The first is where new
    /// items go; the order is the same in every clone, so two clones that read the same lists choose the same one.
    /// </summary>
    public static ICmPossibilityList[] CanonicalOrder(IEnumerable<ICmPossibilityList> lists) =>
        lists.OrderBy(list => list.DateCreated).ThenBy(list => list.Guid.ToString("D"), StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Every list named "Grammar Guide" or the old name, canonical first, lists with the current name before one with the old name so a
    /// list a writer may use is never hidden behind one it may not. Send/Receive can leave several; every one is read.
    /// </summary>
    public static ICmPossibilityList[] AllGuideLists(LcmCache cache)
    {
        var all = cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances()
            .Where(list => Named(list, ListName) || Named(list, OldListName)).ToArray();
        return CanonicalOrder(all.Where(list => Named(list, ListName))).Concat(CanonicalOrder(all.Where(list => !Named(list, ListName)))).ToArray();
    }

    /// <summary>The Guide list that holds <paramref name="item"/>, or null.</summary>
    public static ICmPossibilityList? ListHolding(ICmPossibility item)
    {
        ICmObject? at = item;
        while (at is not null and not ICmPossibilityList) at = at.Owner;
        return at as ICmPossibilityList;
    }

    /// <summary>
    /// The list new Guide items go to, or null when the project has none: the canonical one of all Guide lists. Throws when that list still has the
    /// old name: Motif reads it but writes a Guide only after it is renamed in FieldWorks.
    /// </summary>
    public static ICmPossibilityList? FindList(LcmCache cache, string kind)
    {
        var canonical = AllGuideLists(cache).FirstOrDefault();
        if (canonical is not null && !Named(canonical, ListName))
            throw new InvalidOperationException($"'{kind}': the Guide list is still named '{OldListName}'. " +
                $"Rename it '{ListName}' in FieldWorks before adding a section.");
        return canonical;
    }

    /// <summary>The Guide list an edit of <paramref name="id"/> belongs to: the list that holds the item, else the canonical list.</summary>
    public static ICmPossibilityList? FindListFor(LcmCache cache, string kind, string id) =>
        FindAny(cache, id) is { } found && ListHolding(found) is { } holder ? holder : FindList(cache, kind);

    /// <summary>
    /// The item whose number or canonical id is <paramref name="id"/> in any Guide list, or null. Throws <see cref="GdrSectionAmbiguousException"/>
    /// when two lists each hold a different section with that number; a canonical id is never ambiguous.
    /// </summary>
    public static ICmPossibility? FindAny(LcmCache cache, string id)
    {
        var found = AllGuideLists(cache).Select(list => Find(cache, list, id)).Where(item => item is not null).Select(item => item!)
            .GroupBy(item => item.Guid).Select(group => group.First()).ToArray();
        if (found.Length > 1)
            throw new GdrSectionAmbiguousException($"More than one Grammar Guide section is named '{id}': " +
                string.Join(" and ", found.Select(item => CanonicalId.FromGuid(item.Guid).Value)) + ". Name one by its canonical id.");
        return found.FirstOrDefault();
    }

    /// <summary>
    /// Warnings for what Send/Receive can leave behind (#1411, #1412): each Guide list and each Guide Sources list beyond the canonical one, naming its
    /// guid and how to merge it, and each section number that two lists both hold. Reads merge every list, so nothing here hides a row.
    /// </summary>
    public static IReadOnlyList<string> ListWarnings(LcmCache cache)
    {
        var warnings = new List<string>();
        void Extras(ICmPossibilityList[] lists, string what) => warnings.AddRange(ExtraListWarnings(lists, what));
        var guides = AllGuideLists(cache);
        Extras(guides, "Grammar Guide");
        if (guides.Length > 1)
            foreach (var group in guides.SelectMany(list => list.ReallyReallyAllPossibilities.Where(item => !IsGuideData(item))
                         .Select(item => (Number: NumberOf(cache, item).Normalize(NormalizationForm.FormD).ToUpperInvariant(), Item: item)))
                         .Where(pair => pair.Number.Length > 0).GroupBy(pair => pair.Number).Where(group => group.Count() > 1))
                warnings.Add($"The section number {group.Key} is held by {string.Join(" and ", group.Select(pair => CanonicalId.FromGuid(pair.Item.Guid).Value))}, " +
                    "in different Guide lists. Motif reads both and a lookup by number finds the one in the first list; give one a new number in FieldWorks or merge the lists.");
        Extras(SourceLists(cache), "Guide Sources");
        return warnings;
    }

    /// <summary>
    /// One warning for each list of <paramref name="lists"/> (canonical first) beyond the first: its name, guid and item count, the list new items go to,
    /// and how to merge it in FieldWorks. Empty when there is one list or none.
    /// </summary>
    public static IEnumerable<string> ExtraListWarnings(ICmPossibilityList[] lists, string what)
    {
        for (var index = 1; index < lists.Length; index++)
            yield return $"A second {what} list '{TextOf(lists[index])}' ({CanonicalId.FromGuid(lists[index].Guid).Value}, {lists[index].ReallyReallyAllPossibilities.Count()} items) exists beside " +
                $"'{TextOf(lists[0])}' ({CanonicalId.FromGuid(lists[0].Guid).Value}); Motif reads both and adds new items to the first. " +
                $"To merge them, open FieldWorks, move the items of '{TextOf(lists[index])}' into '{TextOf(lists[0])}' (cut and paste in the list editor, keeping each item's links), then delete the empty list.";
    }

    private static string TextOf(ICmPossibilityList list) =>
        list.Name.AvailableWritingSystemIds.Select(ws => list.Name.get_String(ws).Text).FirstOrDefault(text => !string.IsNullOrEmpty(text)) ?? "";

    /// <summary>The abbreviation text of <paramref name="item"/> in any writing system, or empty.</summary>
    public static string NumberOf(LcmCache cache, ICmPossibility item)
    {
        foreach (var ws in new[] { cache.DefaultAnalWs, cache.DefaultVernWs }.Concat(item.Abbreviation.AvailableWritingSystemIds))
        {
            var text = item.Abbreviation.get_String(ws).Text;
            if (!string.IsNullOrEmpty(text)) return text;
        }
        return "";
    }

    private static readonly Regex HighWaterText = new(@"highest GDR-(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The highest number the list has ever given out, from its own Description, or 0 when it records none.</summary>
    public static long HighWater(LcmCache cache, ICmPossibilityList? list) =>
        list is not null && HighWaterText.Match(list.Description.get_String(cache.DefaultAnalWs).Text ?? "") is { Success: true } match &&
            long.TryParse(match.Groups[1].Value, out var value) ? value : 0;

    /// <summary>Records <paramref name="number"/> as given out, so a later delete of it never frees it for reuse. Never lowers the mark.</summary>
    internal static void RecordHighWater(LcmCache cache, ICmPossibilityList list, string number)
    {
        if (Number.Match(number) is not { Success: true } match || !long.TryParse(match.Groups[1].Value, out var value) ||
            value <= HighWater(cache, list)) return;
        var ws = cache.DefaultAnalWs;
        list.Description.set_String(ws, TsStringUtils.MakeString(
            $"Motif numbers sections GDR-n and never reuses a number: highest GDR-{value} given out. Leave this line as it is.", ws));
    }

    /// <summary>
    /// Gives a new Guide list the properties FieldWorks gives a custom list made with Tools, Configure, Custom Lists
    /// (CustomListDlg): hierarchical (depth 127), shown by name, in the order the person sets (not sorted), analysis
    /// writing systems, duplicates allowed. The item class is the one <c>CreateUnowned</c> sets, and the list has no owner.
    /// </summary>
    internal static void ConfigureNewList(ICmPossibilityList list)
    {
        list.DisplayOption = (int)PossNameType.kpntName;
        list.PreventDuplicates = false;
        list.IsSorted = false;
        list.WsSelector = WritingSystemServices.kwsAnals;
        list.IsVernacular = false;
        list.Depth = 127;
    }

    /// <summary>The next permanent <c>GDR-n</c>: one more than the largest of the list's own mark, <paramref name="storedFloor"/> (Motif's store mark and open Drafts) and the numbers it holds, <c>GDR-1</c> for a new list.</summary>
    public static string NextNumber(LcmCache cache, ICmPossibilityList? list, long storedFloor = 0)
    {
        var lists = AllGuideLists(cache).Concat(list is null ? [] : [list]).Distinct().ToArray();
        var largest = Math.Max(lists.Select(l => HighWater(cache, l)).DefaultIfEmpty(0).Max(), storedFloor);
        foreach (var item in lists.SelectMany(l => l.ReallyReallyAllPossibilities))
            if (Number.Match(NumberOf(cache, item).Normalize(NormalizationForm.FormD)) is { Success: true } match &&
                long.TryParse(match.Groups[1].Value, out var value) && value > largest)
                largest = value;
        return "GDR-" + (largest + 1);
    }

    /// <summary>The item whose number or canonical id is <paramref name="id"/>, or null.</summary>
    public static ICmPossibility? Find(LcmCache cache, ICmPossibilityList list, string id)
    {
        var wanted = id.Normalize(NormalizationForm.FormD);
        return list.ReallyReallyAllPossibilities.FirstOrDefault(item => !IsGuideData(item) && (
            string.Equals(NumberOf(cache, item).Normalize(NormalizationForm.FormD), wanted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(CanonicalId.FromGuid(item.Guid).Value, id, StringComparison.Ordinal)));
    }

    /// <summary>
    /// True when <paramref name="item"/> is an evidence sub-item (#1274), not a Guide section: owned by another item, named
    /// <c>Evidence: ...</c>, with a Discussion that opens with the <c>motif-evidence</c> fence. All three must hold, so a
    /// section whose prose merely starts with the fence stays a section. Guide readers and lookups skip evidence items.
    /// </summary>
    public static bool IsEvidenceItem(ICmPossibility item) =>
        item.Owner is ICmPossibility &&
        item.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>().FirstOrDefault() is { } first &&
        SIL.Motif.Contract.Gdr.GuideEvidenceBlock.Opens(first.Contents?.Text) &&
        item.Name.AvailableWritingSystemIds.Any(ws =>
            item.Name.get_String(ws).Text?.StartsWith(SIL.Motif.Contract.Gdr.GuideEvidenceBlock.NamePrefix, StringComparison.Ordinal) == true);

    /// <summary>
    /// True when <paramref name="item"/> is an ambiguity pattern item (#1455): owned by another item, with a Discussion that opens with
    /// the <c>motif-pattern</c> fence, whatever its name. A person who renames it in FieldWorks does not turn it into a section;
    /// the pattern reads unreadable instead (<see cref="HasPatternName"/>). A top-level section is owned by its list, so it never is one.
    /// </summary>
    public static bool IsPatternItem(ICmPossibility item) =>
        item.Owner is ICmPossibility &&
        item.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>().FirstOrDefault() is { } first &&
        SIL.Motif.Contract.Gdr.GuidePatternBlock.Opens(first.Contents?.Text);

    /// <summary>True when the name of <paramref name="item"/> still starts <c>Ambiguity: </c>, as a pattern item is named when staged.</summary>
    public static bool HasPatternName(ICmPossibility item) =>
        item.Name.AvailableWritingSystemIds.Any(ws =>
            item.Name.get_String(ws).Text?.StartsWith(SIL.Motif.Contract.Gdr.GuidePatternBlock.NamePrefix, StringComparison.Ordinal) == true);

    /// <summary>True when <paramref name="item"/> is a concurrent form of an ambiguity pattern: any item a pattern item owns.</summary>
    public static bool IsPatternFormItem(ICmPossibility item) => item.Owner is ICmPossibility owner && IsPatternItem(owner);

    /// <summary>True when <paramref name="item"/> is Motif's own data under a Guide section, not a section: an evidence item, a pattern or one of its forms.</summary>
    public static bool IsGuideData(ICmPossibility item) => IsEvidenceItem(item) || IsPatternItem(item) || IsPatternFormItem(item);

    /// <summary>
    /// Throws on any write that leaves a Guide section reading as an evidence or pattern item. A name, paragraph, move or custom field
    /// write can do that in a later step, so those items are compared before and after each write.
    /// </summary>
    internal sealed class EvidenceWriteGuard
    {
        private readonly LcmCache cache;
        private readonly Dictionary<Guid, string> before;

        private EvidenceWriteGuard(LcmCache cache, Dictionary<Guid, string> before) => (this.cache, this.before) = (cache, before);

        /// <summary>The guard for any kind but <c>guide/evidence/*</c> and <c>guide/pattern/*</c>, which write those items on purpose.</summary>
        internal static EvidenceWriteGuard? Begin(LcmCache cache, string kind) =>
            IsMotifGuideKind(kind) ? null : new(cache, Current(cache));

        internal void Verify(string kind)
        {
            foreach (var (guid, what) in Current(cache))
            {
                if (before.ContainsKey(guid)) continue;
                throw new InvalidOperationException(
                    $"'{kind}': '{SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value}' would become {what}, which only " +
                    (what == EvidenceWhat ? "'wordform expect' writes; a section cannot be turned into an evidence block."
                        : "'guide pattern add' writes; a section cannot be turned into a pattern block."));
            }
        }

        // These items live only in the Guide list, under either of its names.
        private static Dictionary<Guid, string> Current(LcmCache cache)
        {
            var found = new Dictionary<Guid, string>();
            foreach (var list in cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances())
                if (list.Name.AvailableWritingSystemIds.Any(ws => NameMatches(list.Name.get_String(ws).Text, ListName) || NameMatches(list.Name.get_String(ws).Text, OldListName)))
                    foreach (var item in list.ReallyReallyAllPossibilities)
                    {
                        if (item.DiscussionOA is null) continue;
                        if (IsEvidenceItem(item)) found[item.Guid] = EvidenceWhat;
                        else if (IsPatternItem(item)) found[item.Guid] = PatternWhat;
                    }
            return found;
        }
    }

    private const string EvidenceWhat = "Guide evidence";
    private const string PatternWhat = "a Guide ambiguity pattern";

    /// <summary>True for the operation kinds that write evidence or ambiguity patterns on purpose.</summary>
    internal static bool IsMotifGuideKind(string kind) =>
        kind.StartsWith("guide/evidence/", StringComparison.Ordinal) || kind.StartsWith("guide/pattern/", StringComparison.Ordinal);

    /// <summary>True when any alternative of <paramref name="text"/> is exactly <paramref name="name"/>.</summary>
    public static bool HasName(IMultiAccessorBase text, string name) =>
        text.AvailableWritingSystemIds.Any(ws => string.Equals(
            text.get_String(ws).Text?.Normalize(NormalizationForm.FormD), name.Normalize(NormalizationForm.FormD), StringComparison.Ordinal));

    /// <summary>True when <paramref name="list"/> is the "Guide Sources" list.</summary>
    public static bool IsSourcesList(ICmPossibilityList list) =>
        list.Name.AvailableWritingSystemIds.Any(ws => NameMatches(list.Name.get_String(ws).Text, SIL.Motif.Contract.Gdr.GuideSourceBlock.ListName));

    /// <summary>Every list named "Guide Sources", canonical first. Send/Receive can leave several; every one is read.</summary>
    public static ICmPossibilityList[] SourceLists(LcmCache cache) =>
        CanonicalOrder(cache.ServiceLocator.GetInstance<ICmPossibilityListRepository>().AllInstances().Where(IsSourcesList));

    /// <summary>The list new sources go to: the canonical "Guide Sources" list, or null when the project has none.</summary>
    public static ICmPossibilityList? FindSourcesList(LcmCache cache) => SourceLists(cache).FirstOrDefault();

    /// <summary>The owner chain of <paramref name="target"/>, itself first.</summary>
    private static IEnumerable<ICmObject> SelfAndOwners(ICmObject target)
    {
        for (var at = target; at is not null; at = at.Owner) yield return at;
    }

    /// <summary>
    /// Throws on any write to an evidence or pattern item or what it owns, its Discussion and paragraphs, unless the operation kind is
    /// one of <c>guide/evidence/*</c> or <c>guide/pattern/*</c>, the only kinds that make or change one.
    /// </summary>
    internal static void RequireNotEvidence(ICmObject target, string kind)
    {
        if (IsMotifGuideKind(kind)) return;
        if (!kind.StartsWith("guide/source/", StringComparison.Ordinal) &&
            SelfAndOwners(target).OfType<ICmPossibilityList>().Any(IsSourcesList))
            throw new InvalidOperationException(
                $"'{kind}': '{SIL.Motif.Contract.Ids.CanonicalId.FromGuid(target.Guid).Value}' is a Guide source, which only " +
                "'guide source add' writes; stage the source again instead.");
        if (SelfAndOwners(target).OfType<ICmPossibility>().Any(IsEvidenceItem))
            throw new InvalidOperationException(
                $"'{kind}': '{SIL.Motif.Contract.Ids.CanonicalId.FromGuid(target.Guid).Value}' is Guide evidence, which only " +
                "'wordform expect' changes; clear and stage the rows instead.");
        if (SelfAndOwners(target).OfType<ICmPossibility>().Any(item => IsPatternItem(item)))
            throw new InvalidOperationException(
                $"'{kind}': '{SIL.Motif.Contract.Ids.CanonicalId.FromGuid(target.Guid).Value}' is a Guide ambiguity pattern, which only " +
                "'guide pattern add', 'guide pattern retire' and 'guide reaffirm' write; stage a new pattern, and retire this one, to change what it covers.");
    }
}

/// <summary>Adds a Guide item: the list when the project has none, the item at its place, its number and title.</summary>
internal sealed class GdrSectionCreateHandler : IOperationHandler
{
    internal static readonly GdrSectionCreateHandler Instance = new();
    private GdrSectionCreateHandler() { }

    private const string Kind = GdrSectionOperationKinds.Create;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var after = operation.After ?? throw new InvalidOperationException($"'{Kind}' requires after.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["id", "title", "ws", "parent", "after"], Kind);
        var number = ClosedPayloadParsing.GetRequiredString(after, "id", Kind).Normalize(NormalizationForm.FormD);
        var title = ClosedPayloadParsing.GetRequiredString(after, "title", Kind).Normalize(NormalizationForm.FormD);
        var wsTag = ClosedPayloadParsing.GetRequiredString(after, "ws", Kind);
        var parentId = Optional(after, "parent");
        var afterId = Optional(after, "after");
        if (number.Trim().Length == 0 || title.Trim().Length == 0)
            throw new InvalidOperationException($"'{Kind}': a Guide item needs a number and a title.");
        var ws = cache.WritingSystemFactory.GetWsFromStr(wsTag);
        if (ws == 0)
            throw new InvalidOperationException($"'{Kind}': writing system tag '{wsTag}' is not known to this project.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "CmPossibility");
        // A new section goes to the list that holds its parent, else to the canonical list (#1411).
        var list = parentId is not null && GdrSectionSupport.FindAny(cache, parentId) is { } parentFound && GdrSectionSupport.ListHolding(parentFound) is { } parentList
            ? parentList : GdrSectionSupport.FindList(cache, Kind);
        if (GdrSectionSupport.FindAny(cache, number) is { } holder && holder.Guid != entityId.ToGuid())
            throw new InvalidOperationException($"'{Kind}': the number '{number}' is already in use; add the section again to take the next one.");

        var before = Read(cache, entityId, number);
        var analysis = cache.DefaultAnalWs;
        if (list is null)
        {
            list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GdrSectionSupport.ListName, analysis);
            GdrSectionSupport.ConfigureNewList(list);
        }
        ICmPossibility? parent = null;
        if (parentId is not null)
            parent = FindIn(cache, list, parentId) ?? throw new InvalidOperationException(
                $"'{Kind}': the parent '{parentId}' is not in the Grammar Guide.");
        var siblings = parent is null ? list.PossibilitiesOS : parent.SubPossibilitiesOS;
        var index = siblings.Count;
        if (afterId is not null)
        {
            var sibling = FindIn(cache, list, afterId) ?? throw new InvalidOperationException(
                $"'{Kind}': the section '{afterId}' to follow is not in the Grammar Guide.");
            if (!siblings.Contains(sibling))
                throw new InvalidOperationException($"'{Kind}': '{afterId}' is not under the same parent, so a section cannot follow it there.");
            index = siblings.IndexOf(sibling) + 1;
        }
        var item = parent is null
            ? cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(entityId.ToGuid(), list)
            : cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(entityId.ToGuid(), parent);
        if (index < siblings.Count - 1) siblings.MoveTo(siblings.Count - 1, siblings.Count - 1, siblings, index);
        item.Abbreviation.set_String(analysis, TsStringUtils.MakeString(number, analysis));
        item.Name.set_String(ws, TsStringUtils.MakeString(title, ws));
        GdrSectionSupport.RecordHighWater(cache, list, number);
        touchedTargets.Add(id);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, before, Read(cache, entityId, number));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        var number = operation.After is { ValueKind: System.Text.Json.JsonValueKind.Object } after &&
            after.TryGetProperty("id", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString() ?? "" : "";
        var current = Read(cache, entityId, number.Normalize(NormalizationForm.FormD));
        return new ExpectedEffect(id, SnapshotFields.GuideSections, current, current);
    }

    private static string? Optional(System.Text.Json.JsonElement after, string name) =>
        after.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;

    private static ICmPossibility? FindIn(LcmCache cache, ICmPossibilityList list, string id) => GdrSectionSupport.Find(cache, list, id);

    // The footprint: whether the item exists, the identity names something else, or another item holds the number.
    private static Dictionary<string, string> Read(LcmCache cache, CanonicalId entityId, string number)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lists = GdrSectionSupport.AllGuideLists(cache);
        var inList = lists.Any(list => list.ReallyReallyAllPossibilities.Any(item => item.Guid == entityId.ToGuid()));
        if (inList) result["ref"] = entityId.Value;
        else if (cache.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(entityId.ToGuid()))
            result["collision"] = entityId.Value;
        if (number.Length > 0 && GdrSectionSupport.FindAny(cache, number) is { } holder && holder.Guid != entityId.ToGuid())
            result["numberHeldBy"] = CanonicalId.FromGuid(holder.Guid).Value;
        return result;
    }
}

/// <summary>A staged move whose section is no longer under the parent it was staged from.</summary>
internal sealed class GdrMoveStaleRefusal(string message)
    : ProposalRefusalException(SIL.Motif.Contract.Commands.RefusalCodes.GdrMoveStale, SIL.Motif.Contract.Responses.FailureReason.Refused,
        message, new Dictionary<string, string>());

/// <summary>Moves a Guide item, with its subtree, under another parent or to another place among its siblings.</summary>
internal sealed class GdrSectionMoveHandler : IOperationHandler
{
    internal static readonly GdrSectionMoveHandler Instance = new();
    private GdrSectionMoveHandler() { }

    private const string Kind = GdrSectionOperationKinds.Move;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException($"'{Kind}' requires after.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["from", "parent", "after", "before"], Kind);
        var from = ClosedPayloadParsing.GetRequiredString(after, "from", Kind);
        var parentId = Optional(after, "parent");
        var afterId = Optional(after, "after");
        var beforeId = Optional(after, "before");
        if (afterId is not null && beforeId is not null)
            throw new InvalidOperationException($"'{Kind}': give 'after' or 'before', not both.");
        var (id, section) = TargetResolution.Resolve<ICmPossibility>(cache, operation, Kind);
        var list = GdrSectionSupport.ListHolding(section);
        if (list is null || !GdrSectionSupport.AllGuideLists(cache).Contains(list))
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not in the Grammar Guide.");
        var current = section.Owner is ICmPossibility owner ? CanonicalId.FromGuid(owner.Guid).Value : "";
        if (current != from)
            throw new GdrMoveStaleRefusal($"'{Kind}': the section is no longer under the parent the move was staged from; stage the move again.");
        var before = Read(section);
        ICmPossibility? parent = null;
        if (parentId is not null)
            parent = GdrSectionSupport.Find(cache, list, parentId) ?? throw new InvalidOperationException(
                $"'{Kind}': the new parent '{parentId}' is not in the Grammar Guide.");
        for (ICmObject walk = parent!; walk is ICmPossibility step; walk = step.Owner)
            if (step.Guid == section.Guid)
                throw new InvalidOperationException($"'{Kind}': a section cannot move under itself or its own descendant.");
        var siblings = parent is null ? list.PossibilitiesOS : parent.SubPossibilitiesOS;
        var neighbour = afterId ?? beforeId;
        var index = siblings.Count;
        if (neighbour is not null)
        {
            var sibling = GdrSectionSupport.Find(cache, list, neighbour) ?? throw new InvalidOperationException(
                $"'{Kind}': the section '{neighbour}' is not in the Grammar Guide.");
            if (sibling.Guid == section.Guid || !siblings.Contains(sibling))
                throw new InvalidOperationException($"'{Kind}': '{neighbour}' is not under the new parent.");
            index = siblings.IndexOf(sibling) + (afterId is not null ? 1 : 0);
        }
        if (siblings.Contains(section))
        {
            var at = siblings.IndexOf(section);
            if (at < index) index--;
            if (at != index) siblings.MoveTo(at, at, siblings, index);
        }
        else siblings.Insert(index, section);
        touchedTargets.Add(id);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, before, Read(section));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, section) = TargetResolution.Resolve<ICmPossibility>(cache, operation, Kind);
        var current = Read(section);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, current, current);
    }

    private static string? Optional(System.Text.Json.JsonElement after, string name) =>
        after.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;

    // The footprint: the item's parent and its place among that parent's children.
    private static Dictionary<string, string> Read(ICmPossibility section)
    {
        var siblings = section.Owner is ICmPossibility owner ? owner.SubPossibilitiesOS.Cast<ICmObject>().ToList()
            : section.Owner is ICmPossibilityList list ? list.PossibilitiesOS.Cast<ICmObject>().ToList() : [];
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["parent"] = section.Owner is ICmPossibility parent ? CanonicalId.FromGuid(parent.Guid).Value : "",
            ["index"] = siblings.IndexOf(section).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}
