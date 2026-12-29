using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.TextEditing.Markdown;
using SIL.TextEditing.Markdown.Records;

namespace SIL.TextEditing.Project
{
    /// <summary>Whether the file's <c>base:</c> matches a fresh export of its record.</summary>
    public enum ProjectRecordBaseVerdict
    {
        /// <summary>The base was not compared: the file did not read as a record of the project, or the record could not be found or exported.</summary>
        NotChecked,
        /// <summary>The base equals the fresh export's, so the project holds what the file was made from.</summary>
        Fresh,
        /// <summary>The base differs from the fresh export's: the project changed after the file was made. The file is refused whole (<see cref="RecordRefusalKind.StaleBase"/>).</summary>
        Stale,
        /// <summary>The file has no <c>base:</c> (<see cref="RecordRefusalKind.MissingBase"/>).</summary>
        Missing,
        /// <summary>The file has no <c>base:</c> and a <c>guid:</c> the project does not have: it plans a new record, diffed against an empty one. There is no export to compare with.</summary>
        New,
        /// <summary>The file has no <c>base:</c> and says exactly what the project's record already holds, so there is nothing to change.</summary>
        Unchanged,
    }

    /// <summary>What <see cref="ProjectRecordImporter.Plan(string, WritableFields?)"/> made of a record file: the changes it would make and what it refuses, and whether the file was made from the
    /// project as it is. It changes nothing in the project.</summary>
    public sealed class ProjectRecordPlan
    {
        internal ProjectRecordPlan(RecordChangeSet changeSet, ProjectRecordBaseVerdict verdict, string? kind, Guid? recordGuid, ProjectRecordExport? export, IReadOnlyList<MarkdownDiagnostic> diagnostics,
            IReadOnlyCollection<Guid>? batchTargets = null, IReadOnlyCollection<Guid>? removed = null)
        {
            BatchTargets = batchTargets ?? Array.Empty<Guid>();
            Removed = removed ?? Array.Empty<Guid>();
            ChangeSet = changeSet;
            BaseVerdict = verdict;
            Kind = kind;
            RecordGuid = recordGuid;
            Export = export;
            Diagnostics = diagnostics;
        }

        /// <summary>The changes to make, in the order to apply them (<see cref="RecordChange.Anchor"/>), and every refusal: the differ's and the project's. A change a refusal
        /// is about is not in <see cref="RecordChangeSet.Changes"/>. A refusal that applies to the whole file (a stale base, say) leaves no change at all.</summary>
        public RecordChangeSet ChangeSet { get; }

        /// <summary>Whether the file's <c>base:</c> matches a fresh export. It only reports the comparison and never decides by itself: whether the file may be used is
        /// <see cref="RecordChangeSet.Refusals"/> (<see cref="RecordChangeSet.IsRefusedWhole"/>).</summary>
        public ProjectRecordBaseVerdict BaseVerdict { get; }

        /// <summary>The record kind the file names, or null.</summary>
        public string? Kind { get; }

        /// <summary>The GUID of the project's record object the file is about (for a partial file, the record that holds the object it names), or null when it could not be found.</summary>
        public Guid? RecordGuid { get; }

        /// <summary>The fresh export the file was compared with, or null when there was none. For diagnostics and display; a lowerer needs only <see cref="ChangeSet"/>.</summary>
        public ProjectRecordExport? Export { get; }

        /// <summary>Every finding of the record-file reader, whatever its severity.</summary>
        public IReadOnlyList<MarkdownDiagnostic> Diagnostics { get; }

        /// <summary>True when there is nothing to change and nothing refused.</summary>
        public bool IsEmpty => ChangeSet.IsEmpty;

        /// <summary>The objects of the batch's other files that an accepted change refers to. Empty when the plan was made with no batch.</summary>
        public IReadOnlyCollection<Guid> BatchTargets { get; }

        /// <summary>The objects an accepted change removes, with every object they own.</summary>
        public IReadOnlyCollection<Guid> Removed { get; }
    }

    /// <summary>A record file read once by <see cref="ProjectRecordImporter.Read"/>: what a plan and a list of the objects it creates both need.</summary>
    public sealed class RecordFileRead
    {
        readonly IReadOnlyCollection<Guid> _guessUsed, _guessToolAsked;

        internal RecordFileRead(RecordReadResult result, IReadOnlyCollection<Guid> linked, bool missedBatch,
            IReadOnlyCollection<Guid> guessUsed, IReadOnlyCollection<Guid> guessToolAsked)
        {
            Result = result;
            Linked = linked;
            MissedBatch = missedBatch;
            _guessUsed = guessUsed;
            _guessToolAsked = guessToolAsked;
        }

        /// <summary>True when every object the read guessed the file creates is one it does (<paramref name="made"/>, from <see cref="ProjectRecordImporter.NewObjects"/>) and none that a link asked the tool of is a lexical entry. A read that holds is the read the complete batch gives.</summary>
        public bool Holds(IReadOnlyDictionary<Guid, string> made) =>
            _guessUsed.All(made.ContainsKey) && _guessToolAsked.All(guid => made[guid] != "LexEntry");

        internal RecordReadResult Result { get; }

        /// <summary>The batch objects the file's links named.</summary>
        internal IReadOnlyCollection<Guid> Linked { get; }

        /// <summary>True when a link named an object that was neither in the project, nor in the batch, nor a guess of the read. A batch that knew more objects could read the file differently, so read it again once the batch is complete.</summary>
        public bool MissedBatch { get; }
    }

    /// <summary>Plans the import of an edited record file, read-only (ADR 0031 Q63, R1d). It exports the file's record again, refuses the file whole when the file's
    /// <c>base:</c> is not that export's (the project changed after the file was made; there is no merge), diffs the file against the fresh export with
    /// <see cref="RecordDiffer"/>, and checks each change against the project: references, writing systems, styles, values the export could not hold, deletion by omission, and
    /// what the host can write. Anything it refuses is a typed <see cref="RecordRefusal"/>. It writes nothing: lowering a plan to project operations is the host's.
    /// The caller owns the cache and serializes access to it.</summary>
    public sealed class ProjectRecordImporter
    {
        /// <summary>For tests and measurement: how many string fields the last rich-text link scan read, and how long it took.</summary>
        internal static (long Fields, long Milliseconds) LastRichLinkScan;

        readonly ProjectRecordExporter _exporter;
        readonly LcmCache _cache;
        readonly IFwMetaDataCache _metadata;
        readonly ProjectPathResolver _paths;

        /// <summary>The project's rich-text links, scanned on first need and kept for every plan this importer makes, so a batch of files scans the project once. The project must not change between plans.</summary>
        Dictionary<Guid, HashSet<Guid>>? _richLinks;

        public ProjectRecordImporter(ProjectRecordExporter exporter)
        {
            _exporter = exporter ?? throw new ArgumentNullException(nameof(exporter));
            _cache = exporter.Cache;
            _metadata = (IFwMetaDataCache)_cache.MetaDataCacheAccessor;
            _paths = new ProjectPathResolver(_cache);
        }

        /// <summary>Plans the import of <paramref name="fileText"/> into the project.</summary>
        /// <param name="writable">What the host can write; null skips that check.</param>
        public static ProjectRecordPlan Plan(LcmCache cache, ProjectRecordSchemaResult schemaResult, string fileText, WritableFields? writable = null)
            => new ProjectRecordImporter(new ProjectRecordExporter(cache, schemaResult)).Plan(fileText, writable);

        RecordBatch? _batch;

        /// <summary>The objects the other files of a batch create and remove, which references and links may name. Set it before planning each file of the batch.</summary>
        public RecordBatch? Batch
        {
            get => _batch;
            set { _batch = value; _exporter.Batch = value; }
        }

        /// <summary>Tests replace the fresh export to reach paths a healthy project cannot.</summary>
        internal Func<string, Guid, ProjectRecordExport>? ExportOverride { get; set; }

        RecordSchema Schema => _exporter.Schema;

        /// <summary>Plans the import of <paramref name="fileText"/>. It never throws for a bad file: whatever is wrong with it is a refusal.</summary>
        /// <param name="writable">What the host can write; null skips that check.</param>
        public ProjectRecordPlan Plan(string fileText, WritableFields? writable = null) => Plan(Read(fileText), writable);

        /// <summary>Reads <paramref name="fileText"/> as a record file against the project and the importer's <see cref="Batch"/>, once, so a host can take the objects it creates and then plan it without reading it again.</summary>
        /// <param name="guessOwn">Take each GUID in the text that the project and batch lack as an object the file creates, so a link to the file's own new objects reads as it will in the complete batch; <see cref="RecordFileRead.Holds"/> says whether the guess was right.</param>
        public RecordFileRead Read(string fileText, bool guessOwn = false)
        {
            if (fileText == null) throw new ArgumentNullException(nameof(fileText));
            _exporter.ClearLinked();
            if (guessOwn)
            {
                var guess = new HashSet<Guid>();
                foreach (System.Text.RegularExpressions.Match token in GuidToken.Matches(fileText))
                    if (Guid.TryParse(token.Value, out var guid) && !Exists(guid) && _batch?.NewObjects.ContainsKey(guid) != true) guess.Add(guid);
                _exporter.SetGuess(guess);
            }
            try
            {
                var read = RecordFileReader.Read(fileText, Schema, _exporter.CreateReadOptions());
                return new RecordFileRead(read, _exporter.LinkedBatchObjects.ToArray(), _exporter.BatchMisses > 0,
                    _exporter.GuessUsed.ToArray(), _exporter.GuessToolAsked.ToArray());
            }
            finally { _exporter.SetGuess(null); }
        }

        static readonly System.Text.RegularExpressions.Regex GuidToken =
            new System.Text.RegularExpressions.Regex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");

        /// <summary>Plans the import of a file already read by <see cref="Read"/>. The plan is the one <see cref="Plan(string, WritableFields)"/> would make, provided the batch is the one the file was read with or, when <see cref="RecordFileRead.MissedBatch"/>, a read made again with the complete batch.</summary>
        public ProjectRecordPlan Plan(RecordFileRead saved, WritableFields? writable = null)
        {
            if (saved == null) throw new ArgumentNullException(nameof(saved));
            _exporter.ClearLinked();
            _exporter.AddLinked(saved.Linked);
            var read = saved.Result;
            var file = read.Document;
            if (file == null || Schema.Kind(file.Kind) == null)
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, null, null, read, MapDiagnostics(read, RecordRefusalKind.UnreadableFile, "The text is not a record file of this project's schema."));

            // A schema change (a custom field added after the export) also changes the base, so it is named first.
            if (read.Diagnostics.Any(d => d.Severity == MarkdownSeverity.Error && d.Id == RecordDiagnosticIds.SchemaMismatch))
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, null, null, read, MapDiagnostics(read, RecordRefusalKind.UnreadableFile, "The file's schema is not this project's."));

            var kind = Schema.Kind(file.Kind)!;
            var record = Locate(kind, file, out string? problem);
            if (record == null)
            {
                // A partial file that names an unknown object and has no base is a create attempt, not a lost record.
                if (file.Base == null && file.Root != null && file.Data.Guid is Guid partialGuid && !Exists(partialGuid) && IsCreatableKind(kind.Name))
                    return Whole(file, ProjectRecordBaseVerdict.NotChecked, null, null, read, new[] { Refusal(RecordRefusalKind.CreatePartial,
                        "A new record must be a whole file. Remove root: or export an existing record to edit part of it.") });
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, null, null, read, new[] { Refusal(RecordRefusalKind.UnknownRecord, problem!) });
            }
            if (!Exists(record.Value) && IsWholeFile(kind, file))
            {
                if (file.Base != null)
                    return Whole(file, ProjectRecordBaseVerdict.NotChecked, record, null, read, new[] { Refusal(RecordRefusalKind.RecordGone,
                        "The file's base: comes from record " + record.Value.ToString("D") + ", which the project no longer has. To create it anew, remove base: and give it a new guid.", record) });
                return PlanCreate(kind, file, record.Value, read, writable);
            }

            ProjectRecordExport export;
            try { export = ExportOverride != null ? ExportOverride(kind.Name, record.Value) : _exporter.Export(kind.Name, record.Value); }
            catch (ArgumentException e)
            {
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, record, null, read, new[] { Refusal(RecordRefusalKind.UnknownRecord, e.Message, record) });
            }
            if (export.Text == null)
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, record, export, read, new[] { Refusal(RecordRefusalKind.ExportFailed, "The project's record could not be written as a file, so the file cannot be compared with it.", record) });

            // A file with no base that already says what the project holds is unchanged: it was never an edit.
            if (file.Base == null && IsUnchanged(file, export, read))
                return new ProjectRecordPlan(new RecordChangeSet(new List<RecordChange>().AsReadOnly(), new List<RecordRefusal>().AsReadOnly(), file.Root != null), ProjectRecordBaseVerdict.Unchanged, kind.Name, record, export, read.Diagnostics);
            if (file.Base == null)
                return Whole(file, ProjectRecordBaseVerdict.Missing, record, export, read,
                    new[] { Refusal(RecordRefusalKind.MissingBase, "The file has no base:, so it cannot be shown to be made from the project as it is. Export the record again and edit that file.", record) });
            if (!string.Equals(file.Base, export.Base, StringComparison.Ordinal))
                return Whole(file, ProjectRecordBaseVerdict.Stale, record, export, read,
                    new[] { Refusal(RecordRefusalKind.StaleBase, "The project's record changed after the file was exported. Export it again and redo the edits; there is no merge.", record) });

            var errors = MapDiagnostics(read, null, null);
            if (errors.Count > 0) return Whole(file, ProjectRecordBaseVerdict.Fresh, record, export, read, errors);

            var baseRead = RecordFileReader.Read(export.Text, Schema, _exporter.CreateReadOptions());
            if (baseRead.Document == null || baseRead.HasErrors)
                return Whole(file, ProjectRecordBaseVerdict.Fresh, record, export, read, new[] { Refusal(RecordRefusalKind.ExportFailed, "The project's record does not read back as a record file, so the file cannot be compared with it.", record) });

            RecordChangeSet diff;
            try { diff = RecordDiffer.Diff(baseRead.Document, file, Schema); }
            catch (ArgumentException e)
            {
                return Whole(file, ProjectRecordBaseVerdict.Fresh, record, export, read, new[] { Refusal(RecordRefusalKind.UnreadableFile, "The file cannot be compared with the project's record: " + e.Message, record) });
            }

            return Check(diff, new CheckRun(this, export, baseRead.Document, writable, record.Value, null), ProjectRecordBaseVerdict.Fresh, kind.Name, record, export, read.Diagnostics);
        }

        /// <summary>Checks each change of a diff against the project, dropping the changes it refuses, and builds the plan.</summary>
        ProjectRecordPlan Check(RecordChangeSet diff, CheckRun run, ProjectRecordBaseVerdict verdict, string kindName, Guid? record, ProjectRecordExport? export, IReadOnlyList<MarkdownDiagnostic> diagnostics)
        {
            var refused = new RecordRefusal?[diff.Changes.Count];
            var dropped = new HashSet<int>();
            var toWithdraw = new Queue<int>();
            var anchored = Enumerable.Range(0, diff.Changes.Count)
                .Where(i => diff.Changes[i].Anchor is { Kind: RecordAnchorKind.Added })
                .ToLookup(i => diff.Changes[i].Anchor!.ChangeIndex);
            run.Expect(diff.Changes);

            void Judge(int i)
            {
                var change = diff.Changes[i];
                refused[i] = change.Anchor != null && change.Anchor.Kind == RecordAnchorKind.Added && dropped.Contains(change.Anchor.ChangeIndex)
                    ? ForChange(RecordRefusalKind.DependsOnRefusedChange, "The change is placed after an added object whose change was refused.", change)
                    : run.Check(i, change);
                if (refused[i] == null) return;
                run.Forget(i);
                dropped.Add(i);
                toWithdraw.Enqueue(i);
            }

            for (int i = 0; i < diff.Changes.Count; i++) Judge(i);
            // A refused change takes its objects away, so only the changes that named them are judged again.
            while (toWithdraw.Count > 0)
            {
                int gone = toWithdraw.Dequeue();
                foreach (var i in run.Withdraw(diff.Changes[gone]).Concat(anchored[gone]))
                    if (!dropped.Contains(i)) Judge(i);
            }
            var accepted = diff.Changes.Where((_, i) => !dropped.Contains(i)).ToList();
            var refusals = diff.Refusals.Concat(refused.OfType<RecordRefusal>()).ToList();
            if (dropped.Count > 0)
            {
                // An anchor names the added object by the index of the change that adds it; the indices shift when changes are taken out.
                foreach (var change in accepted)
                    if (change.Anchor != null && change.Anchor.Kind == RecordAnchorKind.Added)
                        change.Anchor = RecordAnchor.AddedBy(accepted.IndexOf(diff.Changes[change.Anchor.ChangeIndex]));
            }
            return new ProjectRecordPlan(new RecordChangeSet(accepted.AsReadOnly(), refusals.AsReadOnly(), diff.IsPartial), verdict, kindName, record, export, diagnostics, run.BatchTargets.Union(_exporter.LinkedBatchObjects).ToList(), run.Removed);
        }

        // ------------------------------------------------------------------ creating a record

        /// <summary>The kinds whose records a file may create. A list item is never invented from a file; a phonological rule is made by its own composer.</summary>
        static bool IsCreatableKind(string kindName) => kindName == "lexicon/entry" || kindName == "notebook/record";

        /// <summary>For tests and hosts: says whether a GUID belonged to an object the project's home has deleted, so a new object may not take it again. Null when the home keeps no such record.</summary>
        public Func<Guid, bool>? IsRetiredGuid { get; set; }

        bool Exists(Guid guid) => _cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out _);

        static bool IsWholeFile(RecordKind kind, RecordDocument file)
        {
            var path = file.Root == null ? null : ProjectPath.Parse(file.Root);
            return file.Root == null || (path != null && path.Segments.Count == kind.PathSegments && path.Field == null);
        }

        /// <summary>Why <paramref name="guid"/> cannot name a new object, or null: not the nil or all-ones GUID, RFC 4122 variant, and version 4, 5 or 7.</summary>
        internal static string? GuidProblem(Guid guid)
        {
            string text = guid.ToString("D");
            if (guid == Guid.Empty || text.All(c => c == 'f' || c == '-'))
                return text + " is not a usable GUID: the nil and all-ones GUIDs are not allowed.";
            if ("89ab".IndexOf(text[19]) < 0)
                return text + " is not a usable GUID: it is not an RFC 4122 variant GUID.";
            if (text[14] != '4' && text[14] != '5' && text[14] != '7')
                return text + " is not a usable GUID: use a random (version 4), name-based (version 5) or time-ordered (version 7) GUID, lowercase with hyphens.";
            return null;
        }

        /// <summary>True when a file with no <c>base:</c> says exactly what the project's record already holds.</summary>
        bool IsUnchanged(RecordDocument file, ProjectRecordExport export, RecordReadResult read)
        {
            if (read.HasErrors) return false;
            var baseRead = RecordFileReader.Read(export.Text!, Schema, _exporter.CreateReadOptions());
            if (baseRead.Document == null || baseRead.HasErrors) return false;
            try
            {
                var diff = RecordDiffer.Diff(baseRead.Document, file, Schema);
                // A file that creates leaves out what FieldWorks assigns, so those omissions are not edits.
                return diff.Changes.All(c => c.Kind == RecordChangeKind.Clear && c.Field == "homograph-number" || LeftToTheDefaultList(c, file)) && diff.Refusals.All(r => r.Kind == RecordRefusalKind.ComputedField
                    && r.Field.IndexOfAny(new[] { '.', '/', '[' }) < 0 && file.Data[r.Field] == null);
            }
            catch (ArgumentException) { return false; }
        }

        /// <summary>True when <paramref name="change"/> only removes an item of a <c>show-complex-forms-in</c> the file leaves out, and the project
        /// holds the list a new complex form gets without one: its components, or its primary lexemes for a derivation.</summary>
        bool LeftToTheDefaultList(RecordChange change, RecordDocument file)
        {
            const string field = "show-complex-forms-in";
            if (change.Kind != RecordChangeKind.RemoveReference || change.Field != field || change.ObjectGuid is not Guid guid) return false;
            if (ObjectIn(file.Data, guid) is not { } written || written[field] != null) return false;
            if (!_cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out ICmObject found) || found is not ILexEntryRef link) return false;
            bool derivation = link.ComplexEntryTypesRS.Any(type => type.Guid == LexEntryTypeTags.kguidLexTypDerivation);
            var byDefault = derivation ? link.PrimaryLexemesRS : link.ComponentLexemesRS;
            return new HashSet<ICmObject>(link.ShowComplexFormsInRS).SetEquals(byDefault);
        }

        static RecordObject? ObjectIn(RecordValue value, Guid guid) => value switch
        {
            RecordObject found when found.Guid == guid => found,
            RecordObject other => other.Fields.Select(f => ObjectIn(f.Value, guid)).FirstOrDefault(o => o != null),
            RecordList list => list.Items.Select(i => ObjectIn(i, guid)).FirstOrDefault(o => o != null),
            _ => null,
        };

        /// <summary>The objects the file <paramref name="saved"/> was read from would create, by GUID with their classes: for a file that plans a new record, the record and every object it owns; empty for any other file.
        /// A host collects these from every file of a batch before planning any, so one file may refer to another's new objects.</summary>
        public IReadOnlyDictionary<Guid, string> NewObjects(RecordFileRead saved)
        {
            if (saved == null) throw new ArgumentNullException(nameof(saved));
            var found = new Dictionary<Guid, string>();
            var file = saved.Result.Document;
            if (file == null || Schema.Kind(file.Kind) is not { } kind || file.Base != null || file.Data.Guid is not { } guid) return found;
            if (!IsWholeFile(kind, file) || !IsCreatableKind(kind.Name) || Exists(guid) || GuidProblem(guid) != null) return found;
            var root = kind.Roots.FirstOrDefault(r => r.Name == file.Data.Class) ?? kind.Root;
            CheckRun.CollectClasses(file.Data, root, found);
            return found;
        }

        /// <summary>Plans a file for a record the project does not have, and which has no <c>base:</c>: every field is a change against an empty record of the same GUID and class.
        /// The record is made as FieldWorks makes one (ADR 0003 D1); the host lowers the plan.</summary>
        ProjectRecordPlan PlanCreate(RecordKind kind, RecordDocument file, Guid guid, RecordReadResult read, WritableFields? writable)
        {
            if (!IsCreatableKind(kind.Name))
            {
                string why = kind.Name.StartsWith("lists/", StringComparison.Ordinal) ? "Motif never invents list items; add it in FieldWorks."
                    : "a new phonological rule is made by its own composer, not by a file.";
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, guid, null, read, new[] { Refusal(RecordRefusalKind.CreateKindNotCreatable,
                    "A " + kind.Name + " (" + (file.Data.Class ?? kind.Root.Name) + ") cannot be created from a record file: " + why, guid) });
            }
            string? problem = GuidProblem(guid);
            if (problem != null)
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, guid, null, read, new[] { Refusal(RecordRefusalKind.GuidInvalid, problem, guid) });
            if (IsRetiredGuid != null && IsRetiredGuid(guid))
                return Whole(file, ProjectRecordBaseVerdict.NotChecked, guid, null, read, new[] { Refusal(RecordRefusalKind.GuidRetired,
                    guid.ToString("D") + " belonged to an object deleted from this project. A new object needs a new GUID.", guid) });
            var errors = MapDiagnostics(read, null, null);
            if (errors.Count > 0) return Whole(file, ProjectRecordBaseVerdict.New, guid, null, read, errors);

            var empty = new RecordDocument(file.Kind) { Schema = file.Schema, Data = new RecordObject { Guid = guid, Class = file.Data.Class } };
            RecordChangeSet diff;
            try { diff = RecordDiffer.Diff(empty, file, Schema); }
            catch (ArgumentException e)
            {
                return Whole(file, ProjectRecordBaseVerdict.New, guid, null, read, new[] { Refusal(RecordRefusalKind.UnreadableFile, "The new record cannot be planned: " + e.Message, guid) });
            }
            var computed = diff.Refusals.Where(r => r.Kind == RecordRefusalKind.ComputedField).ToList();
            if (computed.Count > 0)
                return Whole(file, ProjectRecordBaseVerdict.New, guid, null, read, computed.Select(r => Refusal(RecordRefusalKind.CreateComputedField,
                    r.Field + " is computed by FieldWorks for a new record. Leave it out.", guid, r.Field)).ToList());
            var reserved = diff.Changes.Where(c => c.ObjectType == "RnGenericRec" && _exporter.FieldBinding("RnGenericRec", c.Field) is { IsCustom: true } binding &&
                binding.Field is "MotifJudgmentId" or "MotifJudgmentData").Select(c => c.Field).Distinct().ToList();
            if (reserved.Count > 0)
                return Whole(file, ProjectRecordBaseVerdict.New, guid, null, read, reserved.Select(field => Refusal(RecordRefusalKind.CreateReservedField,
                    "A new notebook record may not set " + field + ". Motif judgments are made with the judgment commands.", guid, field)).ToList());
            return Check(diff, new CheckRun(this, null, empty, writable, guid, file), ProjectRecordBaseVerdict.New, kind.Name, guid, null, read.Diagnostics);
        }

        // ------------------------------------------------------------------ the file

        ProjectRecordPlan Whole(RecordDocument? file, ProjectRecordBaseVerdict verdict, Guid? record, ProjectRecordExport? export, RecordReadResult read, IReadOnlyList<RecordRefusal> refusals)
        {
            foreach (var r in refusals) r.WholeFile = true;
            return new ProjectRecordPlan(new RecordChangeSet(new List<RecordChange>().AsReadOnly(), refusals.ToList().AsReadOnly(), file?.Root != null), verdict, file?.Kind, record, export, read.Diagnostics);
        }

        static RecordRefusal Refusal(RecordRefusalKind kind, string reason, Guid? obj = null, string field = "")
            => new RecordRefusal(kind, reason) { ObjectGuid = obj, Field = field };

        static RecordRefusal ForChange(RecordRefusalKind kind, string reason, RecordChange c)
            => new RecordRefusal(kind, reason) { ObjectGuid = c.ObjectGuid, Field = c.Field, WritingSystem = c.WritingSystem, Old = c.Old, New = c.New };

        /// <summary>One refusal per error finding of the reader. With a <paramref name="fallback"/> and no error, it is refused for that reason alone.</summary>
        IReadOnlyList<RecordRefusal> MapDiagnostics(RecordReadResult read, RecordRefusalKind? fallback, string? fallbackReason)
        {
            var result = new List<RecordRefusal>();
            foreach (var d in read.Diagnostics.Where(d => d.Severity == MarkdownSeverity.Error))
            {
                RecordRefusalKind kind;
                switch (d.Id)
                {
                    case MarkdownDiagnosticIds.WsUnknown: kind = RecordRefusalKind.UnknownWritingSystem; break;
                    case MarkdownDiagnosticIds.StyleUnknown: kind = RecordRefusalKind.UndefinedStyle; break;
                    case MarkdownDiagnosticIds.LinkNotFound:
                    case MarkdownDiagnosticIds.LinkAmbiguous: kind = RecordRefusalKind.UnknownReference; break;
                    case RecordDiagnosticIds.UnknownField: kind = RecordRefusalKind.UnknownField; break;
                    default: kind = RecordRefusalKind.UnreadableFile; break;
                }
                result.Add(new RecordRefusal(kind, d.Id + " at line " + d.Line + ": " + d.Message + OmissionOf(d)) { Field = read.Document == null ? string.Empty : PathAt(read.Document.Data, d.Start) ?? string.Empty, New = d.Observed });
            }
            if (result.Count == 0 && fallback != null) result.Add(Refusal(fallback.Value, fallbackReason!));
            return result;
        }

        /// <summary>Names why a key the schema lacks is a project's custom field, which record files leave out (a date), so the refusal is not a typo's.</summary>
        string OmissionOf(MarkdownDiagnostic d) => d.Id == RecordDiagnosticIds.UnknownField &&
            _exporter.Result.OmittedCustomFields.FirstOrDefault(o => d.Message.Contains("'" + ProjectRecordSchema.CustomKey(o.Class, o.Field) + "'", StringComparison.Ordinal)) is { } omitted
            ? " That is the project's custom field " + omitted.Class + "." + omitted.Field + ", which record files leave out: " + omitted.Reason + " Edit it in FieldWorks."
            : "";

        /// <summary>The field path of the innermost value whose source range holds the offset.</summary>
        static string? PathAt(RecordValue value, int offset)
        {
            string? best = value.Range != null && value.Range[0] <= offset && offset < value.Range[1] && value.Path.Length > 0 ? value.Path : null;
            IEnumerable<RecordValue> children = value is RecordObject o ? o.Fields.Select(f => f.Value)
                : value is RecordList l ? l.Items : value is RecordAlternatives a ? a.Items.Select(i => (RecordValue)i.Value) : Enumerable.Empty<RecordValue>();
            foreach (var child in children)
            {
                var inner = PathAt(child, offset);
                if (inner != null) best = inner;
            }
            return best;
        }

        /// <summary>The GUID of the project's record object the file is about.</summary>
        Guid? Locate(RecordKind kind, RecordDocument file, out string? problem)
        {
            problem = null;
            var path = file.Root == null ? null : ProjectPath.Parse(file.Root);
            if (IsWholeFile(kind, file))
            {
                if (file.Data.Guid != null) return file.Data.Guid;
                problem = "The file's record-data has no guid:, so the record it is about cannot be found.";
                return null;
            }
            if (file.Data.Guid is Guid named)
            {
                if (_cache.ServiceLocator.ObjectRepository.TryGetObject(named, out var obj))
                {
                    var top = TopRoot(kind, obj);
                    if (top != null) return top.Guid;
                }
                problem = "The project has no " + kind.Name + " record holding the object the file names.";
                return null;
            }
            if (path != null)
            {
                var recordPath = new ProjectPath(path.Segments.Take(kind.PathSegments).ToList());
                var found = _paths.Resolve(recordPath, out _);
                if (found == null) found = NotebookRecord(kind, recordPath);
                if (found != null) return found;
            }
            problem = "The root: of the file names no record of the project.";
            return null;
        }

        static ICmObject? TopRoot(RecordKind kind, ICmObject obj)
        {
            ICmObject? top = null;
            for (var at = obj; at != null; at = at.Owner)
                if (kind.Roots.Any(r => r.Name == at.ClassName)) top = at;
            return top;
        }

        Guid? NotebookRecord(RecordKind kind, ProjectPath path)
        {
            if (kind.Name != "notebook/record" || path.Segments.Count < 2) return null;
            var notebook = _cache.LangProject.ResearchNotebookOA;
            if (notebook == null) return null;
            var segment = path.Segments[1];
            var matches = notebook.RecordsOC.Where(r => segment.GuidSuffix != null ? r.Guid.ToString("N").StartsWith(segment.GuidSuffix, StringComparison.OrdinalIgnoreCase) : r.Guid.ToString("D") == segment.Name).ToList();
            return matches.Count == 1 ? matches[0].Guid : (Guid?)null;
        }

        // ------------------------------------------------------------------ the checks

        sealed class Leaf
        {
            public RecordObjectType Owner = null!;
            public RecordField Field = null!;
            public int Flid;
        }

        sealed class CheckRun
        {
            readonly ProjectRecordImporter _in;
            readonly ProjectRecordExport? _export;
            readonly WritableFields? _writable;
            readonly HashSet<Guid> _newGuids = new HashSet<Guid>();
            readonly Dictionary<Guid, string> _newClasses = new Dictionary<Guid, string>();
            readonly SortedDictionary<int, Guid[]> _batchTargets = new SortedDictionary<int, Guid[]>();
            readonly List<Guid> _passing = new List<Guid>();
            readonly SortedDictionary<int, Guid[]> _removed = new SortedDictionary<int, Guid[]>();
            readonly List<Guid> _removing = new List<Guid>();
            readonly Dictionary<Guid, List<int>> _namedBy = new Dictionary<Guid, List<int>>();
            readonly List<Guid> _naming = new List<Guid>();
            readonly bool _creating;
            readonly HashSet<Guid> _documentGuids = new HashSet<Guid>();
            readonly HashSet<string> _locked = new HashSet<string>(StringComparer.Ordinal);
            readonly SchemaBindings _bindings;
            readonly IFwMetaDataCache _metadata;
            readonly LcmCache _cache;
            readonly Guid _record;

            public CheckRun(ProjectRecordImporter importer, ProjectRecordExport? export, RecordDocument baseDocument, WritableFields? writable, Guid record, RecordDocument? created)
            {
                _in = importer;
                _export = export;
                _writable = writable;
                _creating = created != null;
                if (created != null)
                {
                    foreach (var g in Guids(created.Data)) _newGuids.Add(g);
                    var kind = importer.Schema.Kind(created.Kind);
                    var root = kind?.Roots.FirstOrDefault(r => r.Name == created.Data.Class) ?? kind?.Root;
                    CollectClasses(created.Data, root);
                }
                _bindings = importer._exporter.Result.Bindings;
                _metadata = importer._metadata;
                _cache = importer._cache;
                _record = record;
                Collect(baseDocument.Data);
                if (export != null) foreach (var u in export.Unexported) Lock(u);
            }

            /// <summary>The objects of the batch's other files that accepted changes refer to.</summary>
            public IReadOnlyCollection<Guid> BatchTargets => new HashSet<Guid>(_batchTargets.Values.SelectMany(g => g));

            /// <summary>The objects accepted changes remove, with the objects they own.</summary>
            public IReadOnlyCollection<Guid> Removed => new HashSet<Guid>(_removed.Values.SelectMany(g => g));

            /// <summary>Counts the objects the changes to an existing record add as ones the other changes may name.</summary>
            public void Expect(IReadOnlyList<RecordChange> changes)
            {
                if (_creating) return;
                foreach (var change in changes)
                {
                    if (change.Kind != RecordChangeKind.AddObject || change.Subtree is not { } subtree) continue;
                    _newGuids.UnionWith(Guids(subtree));
                    var leaf = Resolve(change);
                    if (leaf != null) CollectClasses(subtree, TypeOf(subtree, leaf.Field.IsList ? leaf.Field.Item! : leaf.Field));
                }
            }

            /// <summary>Stops counting the objects a refused change adds, and returns the changes that named one of them.</summary>
            public IEnumerable<int> Withdraw(RecordChange refused)
            {
                if (_creating || refused.Kind != RecordChangeKind.AddObject || refused.Subtree is not { } subtree)
                    return Array.Empty<int>();
                var named = new List<int>();
                foreach (var guid in Guids(subtree))
                    if (_newGuids.Remove(guid) && _namedBy.TryGetValue(guid, out var users)) named.AddRange(users);
                return named;
            }

            /// <summary>Forgets what a refused change referred to and removed.</summary>
            public void Forget(int index)
            {
                _batchTargets.Remove(index);
                _removed.Remove(index);
            }

            void CollectClasses(RecordObject o, RecordObjectType? type) => CollectClasses(o, type, _newClasses);

            /// <summary>The class of every new object: its <c>class:</c>, or the one type its field allows.</summary>
            internal static void CollectClasses(RecordObject o, RecordObjectType? type, Dictionary<Guid, string> into)
            {
                if (o.Guid != null && (o.Class ?? type?.Name) is { } name) into[o.Guid.Value] = name;
                if (type == null) return;
                foreach (var pair in o.Fields)
                {
                    var field = type.Field(pair.Key);
                    if (field == null) continue;
                    if (pair.Value is RecordObject child && field.Kind == RecordFieldKind.Object) CollectClasses(child, TypeOf(child, field), into);
                    else if (pair.Value is RecordList list && field.Item != null && field.Item.Kind == RecordFieldKind.Object)
                        foreach (var item in list.Items) if (item is RecordObject c) CollectClasses(c, TypeOf(c, field.Item), into);
                }
            }

            void Collect(RecordObject o)
            {
                if (o.Guid != null) _documentGuids.Add(o.Guid.Value);
                foreach (var f in o.Fields)
                {
                    if (f.Value is RecordObject child) Collect(child);
                    else if (f.Value is RecordList list) foreach (var item in list.Items) if (item is RecordObject c) Collect(c);
                }
            }

            /// <summary>An unexported value locks the record field that holds it: the object with a GUID in the file that is, or owns, the object with the value, and the key of its field.</summary>
            void Lock(UnexportedValue u)
            {
                // A timestamp is bookkeeping that liblcm stamps itself when the field is written, so it never locks a field.
                if (u.Field == "(record)" || IsTimestamp(u) || !_cache.ServiceLocator.ObjectRepository.TryGetObject(u.Object, out var obj)) return;
                if (_documentGuids.Contains(obj.Guid))
                {
                    int flid = FieldId(obj.ClassName, u.Field);
                    string? key = flid == 0 ? null : KeyOf(obj.ClassName, flid);
                    if (key != null) _locked.Add(LockKey(obj.Guid, key));
                    return;
                }
                for (var child = obj; child.Owner != null; child = child.Owner)
                {
                    var parent = child.Owner;
                    if (!_documentGuids.Contains(parent.Guid)) continue;
                    string? key = KeyOf(parent.ClassName, child.OwningFlid);
                    if (key != null) _locked.Add(LockKey(parent.Guid, key));
                    return;
                }
            }

            static string LockKey(Guid guid, string key) => guid.ToString("D") + "|" + key;

            int FieldId(string className, string field)
            {
                try { return _metadata.GetFieldId(className, field, true); }
                catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is KeyNotFoundException) { return 0; }
            }

            string? KeyOf(string className, int flid)
            {
                if (!_bindings.Keys.TryGetValue(className, out var keys)) return null;
                foreach (var pair in keys) if (pair.Value == flid) return pair.Key;
                return null;
            }

            public RecordRefusal? Check(int index, RecordChange c)
            {
                _passing.Clear();
                _removing.Clear();
                _naming.Clear();
                var refusal = CheckOne(c);
                if (refusal != null) return refusal;
                _batchTargets[index] = _passing.ToArray();
                _removed[index] = _removing.ToArray();
                foreach (var guid in _naming)
                {
                    if (!_namedBy.TryGetValue(guid, out var users)) _namedBy[guid] = users = new List<int>();
                    users.Add(index);
                }
                return null;
            }

            RecordRefusal? CheckOne(RecordChange c)
            {
                Guid owner = c.ObjectGuid ?? _record;
                string top = c.Field.Split('/')[0];
                if (_locked.Contains(LockKey(owner, top)))
                    return ForChange(RecordRefusalKind.UnexportedValue, "The project holds more in " + top + " than the file can show (the export lists it as unexported), so writing it would lose that.", c);

                // Fail closed: a change that cannot be mapped to a project field is never accepted unchecked.
                var leaf = Resolve(c);
                if (leaf == null)
                    return ForChange(RecordRefusalKind.UnknownField, "The change names a field that could not be resolved to a project field, so it cannot be checked.", c);
                if (_writable != null)
                {
                    string declaring = _metadata.GetOwnClsName(leaf.Flid), name = _metadata.GetFieldName(leaf.Flid);
                    if (c.Kind == RecordChangeKind.AddObject)
                    {
                        string created = c.Subtree?.Class ?? leaf.Field.ObjectTypeNames.FirstOrDefault() ?? leaf.Field.Item?.ObjectTypeNames.FirstOrDefault() ?? string.Empty;
                        if (!(_creating ? _writable.CanCreateInNewRecord(declaring, name, created) : _writable.CanCreate(declaring, name, created)))
                            return ForChange(RecordRefusalKind.CreateNotWritable, "Motif cannot create a " + created + " in " + declaring + "." + name + ".", c);
                    }
                    else if (c.Kind == RecordChangeKind.RemoveObject)
                    {
                        var removed = RemovedObject(c);
                        string deleted = removed?.ClassName ?? c.Subtree?.Class ?? leaf.Field.ObjectTypeNames.FirstOrDefault() ?? leaf.Field.Item?.ObjectTypeNames.FirstOrDefault() ?? string.Empty;
                        if (!_writable.CanDelete(declaring, name, deleted))
                            return ForChange(RecordRefusalKind.DeleteNotWritable, "Motif cannot delete a " + deleted + " from " + declaring + "." + name + ".", c);
                    }
                    else if (!_writable.CanWrite(declaring, name))
                        return ForChange(RecordRefusalKind.FieldNotWritable, "Motif cannot write " + declaring + "." + name + ".", c);
                }

                switch (c.Kind)
                {
                    case RecordChangeKind.Set when leaf != null && leaf.Field.Kind == RecordFieldKind.Reference:
                    case RecordChangeKind.AddReference:
                        return CheckTarget(c, c.NewTarget, leaf);
                    case RecordChangeKind.AddObject:
                        return CheckAdded(c, leaf);
                    case RecordChangeKind.RemoveObject:
                        return CheckRemoved(c);
                    default:
                        return null;
                }
            }

            // ---- the field a change writes

            Leaf? Resolve(RecordChange c)
            {
                var type = c.ObjectType == null ? null : _in.Schema.ObjectType(c.ObjectType);
                if (type == null) return null;
                RecordField? field = null;
                RecordObjectType? owner = null;
                foreach (string segment in c.Field.Split('/'))
                {
                    if (segment.Length == 0) continue;
                    if (segment.All(char.IsDigit))
                    {
                        var item = field != null && field.IsList ? field.Item : null;
                        if (item == null || item.Kind != RecordFieldKind.Object || item.ObjectTypes.Count != 1) return null;
                        type = item.ObjectTypes[0];
                        continue;
                    }
                    if (field != null && field.Kind == RecordFieldKind.Object)
                    {
                        if (field.ObjectTypes.Count != 1) return null;
                        type = field.ObjectTypes[0];
                    }
                    field = type.Field(segment);
                    if (field == null) return null;
                    owner = type;
                }
                if (field == null || owner == null || !_bindings.Keys.TryGetValue(owner.Name, out var keys) || !keys.TryGetValue(field.Name, out int flid)) return null;
                return new Leaf { Owner = owner, Field = field, Flid = flid };
            }

            // ---- references

            RecordRefusal? CheckTarget(RecordChange c, Guid? target, Leaf? leaf)
            {
                string? problem = TargetProblem(target, leaf?.Flid ?? 0, out var kind);
                return problem == null ? null : ForChange(kind, problem, c);
            }

            string? TargetProblem(Guid? target, int flid, out RecordRefusalKind kind)
            {
                kind = RecordRefusalKind.UnknownReference;
                if (flid < 0) return "The class of a new object holding this reference could not be determined, so the reference cannot be checked.";
                if (target == null) return "The reference names no object of the project (its link has no guid).";
                // The file's own new objects are not in the project yet, so their class is the one the file gives them.
                string className;
                if (_newGuids.Contains(target.Value) && (_creating || !_in.Exists(target.Value)))
                {
                    _naming.Add(target.Value);
                    if (flid == 0 || !_newClasses.TryGetValue(target.Value, out var newClass)) return null;
                    className = newClass;
                }
                else if (_cache.ServiceLocator.ObjectRepository.TryGetObject(target.Value, out var obj))
                {
                    if (flid == 0) return "The field that holds the reference could not be resolved, so its class cannot be checked.";
                    if (_in._batch?.DeletedBy(target.Value) is { } remover)
                    {
                        kind = RecordRefusalKind.ReferenceToDeleted;
                        return "Another file of the batch (" + remover + ") removes the " + obj.ClassName + " " + target.Value.ToString("D") + ", so a reference to it would dangle.";
                    }
                    className = obj.ClassName;
                }
                else if (_in._batch != null && _in._batch.NewObjects.TryGetValue(target.Value, out var batchClass))
                {
                    if (flid == 0) return "The field that holds the reference could not be resolved, so its class cannot be checked.";
                    className = batchClass;
                    _passing.Add(target.Value);
                }
                else return "The project has no object " + target.Value.ToString("D") + ".";
                int wanted = _metadata.GetDstClsId(flid);
                int have = _metadata.GetClassId(className);
                for (int at = have; ; at = _metadata.GetBaseClsId(at))
                {
                    if (at == wanted) return null;
                    if (at == 0) break;
                }
                kind = RecordRefusalKind.WrongReferenceClass;
                return className + " " + target.Value.ToString("D") + " is not a " + _metadata.GetClassName(wanted) + ", which " + _metadata.GetFieldName(flid) + " holds.";
            }

            // ---- an added object

            RecordRefusal? CheckAdded(RecordChange c, Leaf? leaf)
            {
                var subtree = c.Subtree;
                if (subtree == null) return null;
                foreach (var guid in Guids(subtree))
                {
                    if (_cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out _))
                        return ForChange(RecordRefusalKind.GuidInUse, "The project already has an object " + guid.ToString("D") + ".", c);
                    if (_creating && GuidProblem(guid) is { } badGuid)
                        return ForChange(RecordRefusalKind.GuidInvalid, badGuid, c);
                }
                var type = leaf == null ? null : TypeOf(subtree, leaf.Field.IsList ? leaf.Field.Item! : leaf.Field);
                if (type == null)
                    return ForChange(RecordRefusalKind.UnknownField, "The class of the new object could not be determined, so its fields cannot be checked.", c);
                foreach (var (target, flid) in References(subtree, type))
                {
                    string? problem = TargetProblem(target, flid, out var problemKind);
                    if (problem != null) return ForChange(problemKind, problem, c);
                }
                return null;
            }

            static RecordObjectType? TypeOf(RecordObject o, RecordField field)
                => field.ObjectTypes.FirstOrDefault(t => t.Name == o.Class) ?? (field.ObjectTypes.Count == 1 ? field.ObjectTypes[0] : null);

            static IEnumerable<Guid> Guids(RecordObject o)
            {
                if (o.Guid != null) yield return o.Guid.Value;
                foreach (var f in o.Fields)
                {
                    if (f.Value is RecordObject child) foreach (var g in Guids(child)) yield return g;
                    else if (f.Value is RecordList list)
                        foreach (var item in list.Items) if (item is RecordObject c) foreach (var g in Guids(c)) yield return g;
                }
            }

            IEnumerable<(Guid? Target, int Flid)> References(RecordObject o, RecordObjectType type)
            {
                _bindings.Keys.TryGetValue(type.Name, out var keys);
                foreach (var pair in o.Fields)
                {
                    var field = type.Field(pair.Key);
                    if (field == null) continue;
                    int flid = 0;
                    keys?.TryGetValue(field.Name, out flid);
                    if (pair.Value is RecordScalar scalar && field.Kind == RecordFieldKind.Reference) yield return (scalar.Target, flid);
                    else if (pair.Value is RecordObject child && field.Kind == RecordFieldKind.Object)
                    {
                        var childType = TypeOf(child, field);
                        if (childType != null) foreach (var r in References(child, childType)) yield return r;
                        else yield return (null, -1);
                    }
                    else if (pair.Value is RecordList list && field.Item != null)
                    {
                        foreach (var item in list.Items)
                        {
                            if (item is RecordScalar s && field.Item.Kind == RecordFieldKind.Reference) yield return (s.Target, flid);
                            else if (item is RecordObject c && field.Item.Kind == RecordFieldKind.Object)
                            {
                                var childType = TypeOf(c, field.Item);
                                if (childType != null) foreach (var r in References(c, childType)) yield return r;
                                else yield return (null, -1);
                            }
                        }
                    }
                }
            }

            // ---- a removed object (delete by omission, or any removal)

            ICmObject? RemovedObject(RecordChange c)
            {
                Guid? guid = c.ItemGuid ?? c.Subtree?.Guid;
                return guid != null && _cache.ServiceLocator.ObjectRepository.TryGetObject(guid.Value, out var obj) ? obj : null;
            }

            RecordRefusal? CheckRemoved(RecordChange c)
            {
                var obj = RemovedObject(c);
                if (obj == null)
                    return ForChange(RecordRefusalKind.UnknownDeleteTarget, "The object to delete has no guid or is not in the project, so what it holds cannot be checked.", c);
                var owned = new HashSet<Guid>(obj.AllOwnedObjects.Select(o => o.Guid)) { obj.Guid };
                foreach (var u in _export?.Unexported ?? Enumerable.Empty<UnexportedValue>())
                {
                    if (!owned.Contains(u.Object) || IsTimestamp(u)) continue;
                    return ForChange(RecordRefusalKind.DeleteHasUnexportedData, "The " + obj.ClassName + " " + obj.Guid.ToString("D") + " holds data the file cannot show (" + u.Class + "." + u.Field + "), so deleting it would lose that.", c);
                }
                foreach (var o in new[] { obj }.Concat(obj.AllOwnedObjects))
                    foreach (var referrer in o.ReferringObjects)
                        if (!owned.Contains(referrer.Guid))
                            return ForChange(RecordRefusalKind.DeleteHasIncomingReferences, "Another object of the project (" + referrer.ClassName + " " + referrer.Guid.ToString("D") + ") refers to the " + obj.ClassName + " " + obj.Guid.ToString("D") + " (or an object it owns), so deleting it would break that reference.", c);
                // A link inside rich text is not a liblcm reference; the project's rich text is searched, once per plan and only when something is deleted.
                var links = RichLinks();
                foreach (var g in owned)
                    if (links.TryGetValue(g, out var linkers))
                        foreach (var linker in linkers)
                            if (!owned.Contains(linker))
                                return ForChange(RecordRefusalKind.DeleteHasIncomingReferences, "A link in the text of another object (" + linker.ToString("D") + ") points at the " + obj.ClassName + " " + obj.Guid.ToString("D") + " (or an object it owns), so deleting it would leave that link dangling.", c);
                _removing.AddRange(owned);
                return null;
            }

            /// <summary>For every object GUID that a rich-text link (an object-data run property) names: the GUIDs of the objects whose strings hold such a link. Built on first use by one pass over
            /// every String and MultiString field of every object of the project.</summary>
            Dictionary<Guid, HashSet<Guid>> RichLinks()
            {
                if (_in._richLinks != null) return _in._richLinks;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long read = 0;
                var found = new Dictionary<Guid, HashSet<Guid>>();
                var data = _cache.DomainDataByFlid;
                var managed = (IFwMetaDataCacheManaged)_metadata;
                var fieldsByClass = new Dictionary<int, List<(int Flid, bool Multi)>>();
                foreach (var obj in _cache.ServiceLocator.ObjectRepository.AllInstances())
                {
                    if (!fieldsByClass.TryGetValue(obj.ClassID, out var fields))
                    {
                        fields = new List<(int, bool)>();
                        foreach (int flid in managed.GetFields(obj.ClassID, true, -1))
                        {
                            if (_metadata.get_IsVirtual(flid)) continue;
                            var type = (SIL.LCModel.Core.Cellar.CellarPropertyType)_metadata.GetFieldType(flid);
                            if (type == SIL.LCModel.Core.Cellar.CellarPropertyType.String) fields.Add((flid, false));
                            else if (type == SIL.LCModel.Core.Cellar.CellarPropertyType.MultiString) fields.Add((flid, true));
                        }
                        fieldsByClass[obj.ClassID] = fields;
                    }
                    foreach (var (flid, multi) in fields)
                    {
                        read++;
                        if (!multi) Scan(obj, data.get_StringProp(obj.Hvo, flid), found);
                        else
                        {
                            var m = data.get_MultiStringProp(obj.Hvo, flid);
                            for (int i = 0; i < m.StringCount; i++) Scan(obj, m.GetStringFromIndex(i, out _), found);
                        }
                    }
                }
                ProjectRecordImporter.LastRichLinkScan = (read, clock.ElapsedMilliseconds);
                return _in._richLinks = found;
            }

            static readonly System.Text.RegularExpressions.Regex GuidText = new System.Text.RegularExpressions.Regex(
                "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

            static void Scan(ICmObject owner, ITsString? s, Dictionary<Guid, HashSet<Guid>> found)
            {
                if (s == null || s.Length == 0) return;
                for (int i = 0; i < s.RunCount; i++)
                {
                    string? objData = s.get_Properties(i).GetStrPropValue((int)FwTextPropType.ktptObjData);
                    if (string.IsNullOrEmpty(objData)) continue;
                    foreach (System.Text.RegularExpressions.Match m in GuidText.Matches(objData!))
                        if (Guid.TryParse(m.Value, out var g)) Add(found, g, owner.Guid);
                    // Hot links to objects keep a type character and the GUID's 16 bytes as eight UTF-16 characters. liblcm decodes them code unit by code unit; an encoder would
                    // replace a lone surrogate (about a fifth of all GUIDs have one) and name another GUID.
                    if (objData!.Length == 9)
                        Add(found, SIL.LCModel.Utils.MiscUtils.GetGuidFromObjData(objData.Substring(1)), owner.Guid);
                }
            }

            static void Add(Dictionary<Guid, HashSet<Guid>> found, Guid target, Guid linker)
            {
                if (!found.TryGetValue(target, out var set)) found[target] = set = new HashSet<Guid>();
                set.Add(linker);
            }

            /// <summary>A timestamp (the non-custom DateCreated and DateModified, matched by name) is stamped by liblcm when the object is written and goes with the object when it is deleted. It locks no field and is no data a delete loses.</summary>
            bool IsTimestamp(UnexportedValue u)
            {
                // Only liblcm's own two stamps, by name: a custom field, or any other Time field, may hold a user's data.
                if (u.Field != "DateCreated" && u.Field != "DateModified") return false;
                int flid = FieldId(u.Class, u.Field);
                return flid != 0 && !((IFwMetaDataCacheManaged)_metadata).IsCustom(flid)
                    && (SIL.LCModel.Core.Cellar.CellarPropertyType)_metadata.GetFieldType(flid) == SIL.LCModel.Core.Cellar.CellarPropertyType.Time;
            }
        }
    }
}
