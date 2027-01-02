using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Store;
using SIL.Motif.Host;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Lexicon;

/// <summary>
/// Stages the stems of a PanGloss lexicon document as new entries in one Draft. Each entry takes the GUID its <c>pgl_</c> id
/// encodes, so once a person applies the Proposal PanGloss finds the official entry and marks the stem superseded.
/// </summary>
public static class LexiconDocumentImport
{
    private const string Composer = "ImportLexiconDocument";

    private sealed record Planned(Guid Guid, AuthorLexicalEntryIntent Intent);

    private sealed record Plan(IReadOnlyList<Planned> Entries, int Identical, int Superseded, IReadOnlyList<LexiconDocumentUnmapped> Unmapped,
        (string Id, string Class)? Taken = null, IReadOnlyList<LexiconDocumentNearMatch>? NearMatches = null);

    private const int PageSize = 25;

    /// <summary>Reads the document and reports, or with a Draft name stages, one entry creation per stem.</summary>
    public static CommandOutcome<LexiconDocumentImportResponse> Run(LexiconDocumentImportRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.DraftName is not null &&
            ProposalCommands.PersonOnlyComposersRefusal(ProposalCommands.LexiconDocumentComposers, actor.IsAgent || request.Autonomous) is { } personOnly)
            return CommandOutcome<LexiconDocumentImportResponse>.Refused(personOnly);
        if (ReadFileGuard.Check(request.FilePath, request.ProjectPath, actor, argument: "file_path") is { } confined)
            return CommandOutcome<LexiconDocumentImportResponse>.Refused(confined);
        LexiconDocument document;
        try
        {
            document = LexiconDocumentReader.Read(File.ReadAllText(request.FilePath));
        }
        catch (LexiconDocumentException exception) when (exception.Code == RefusalCodes.LexiconDocumentSchemaUnsupported)
        {
            return Refused(RefusalCodes.LexiconDocumentSchemaUnsupported, FailureReason.InvalidArgument, exception.Message);
        }
        catch (LexiconDocumentException exception)
        {
            return Refused(RefusalCodes.LexiconDocumentInvalid, FailureReason.InvalidArgument, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Refused(RefusalCodes.LexiconDocumentFileUnreadable, FailureReason.InvalidArgument,
                "The lexicon document could not be read: " + exception.GetType().Name + ".", ("file", Path.GetFileName(request.FilePath)));
        }
        var offset = ResultPaging.OffsetOrInvalid(request.Cursor);
        var limit = request.Limit ?? PageSize;
        if (offset < 0 || !ResultPaging.IsValid(offset, limit))
            return Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"The cursor must be a nextCursor this command returned, and the limit a whole number from 1 to {ResultPaging.MaxLimit}.");
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<LexiconDocumentImportResponse>.Refused(located.Refusal!);
        var read = ProjectStoreCommand.RunOperation(request.ProjectPath, () =>
            ProjectReadCache.ReadSaved(located.Value!, (_, cache) => CommandOutcome<Plan>.Success(PlanFor(cache, document))));
        if (!read.Succeeded) return CommandOutcome<LexiconDocumentImportResponse>.Refused(read.Refusal!);
        var plan = read.Value!;
        if (plan.Taken is { } taken)
            return Refused(RefusalCodes.LexiconDocumentGuidTaken, FailureReason.Refused,
                $"The entry id {taken.Id} is already the id of a {taken.Class} in the project, not a lexical entry, so nothing was staged.",
                ("id", taken.Id), ("class", taken.Class));
        if (request.DraftName is null) return CommandOutcome<LexiconDocumentImportResponse>.Success(Summary(document, plan, "dry-run", null, offset, limit));
        if (plan.Entries.Count == 0)
            return Refused(RefusalCodes.LexiconDocumentNothingToStage, FailureReason.Refused,
                "No stem is left to stage: each is already in the project, superseded or cannot be mapped, so no Draft was made.",
                ("identical", plan.Identical.ToString(CultureInfo.InvariantCulture)),
                ("unmapped", plan.Unmapped.Count.ToString(CultureInfo.InvariantCulture)));

        var created = ProposalCommands.New(new(request.ProjectPath, MotifProductVersion.CurrentText, request.DraftName, "Lexicon document import"), actor);
        if (!created.Succeeded) return CommandOutcome<LexiconDocumentImportResponse>.Refused(created.Refusal!);
        BeforeStage.Value?.Invoke();
        var changed = false;
        var staged = ProposalCommands.StageLexiconDocument(request.ProjectPath, request.DraftName, Path.GetFileName(request.FilePath),
            plan.Entries.Count, cache =>
            {
                var again = PlanFor(cache, document);
                if (again.Taken is not null || again.Entries.Count != plan.Entries.Count || !again.Entries.Select(entry => entry.Guid).SequenceEqual(plan.Entries.Select(entry => entry.Guid)))
                {
                    changed = true;
                    throw new InvalidOperationException("The project changed since the preview.");
                }
                using var duplicateScope = DuplicateEntryGuard.BeginProjectOnly(new EntryLookup());
                return again.Entries.SelectMany(entry => AuthorLexicalEntryComposer.Build(cache, entry.Intent,
                    new NewEntryIds(CanonicalId.FromGuid(entry.Guid), CanonicalId.Mint(), CanonicalId.Mint(), CanonicalId.Mint()),
                    () => CanonicalId.Mint())).ToList();
            }, actor, request.Autonomous);
        if (!staged.Succeeded)
        {
            // A Draft this command made and could not fill is not left behind.
            var discarded = ProposalCommands.DiscardNamedDraft(new(request.ProjectPath, MotifProductVersion.CurrentText, request.DraftName, null), actor);
            var leftover = discarded.Succeeded ? " The empty Draft was discarded." : $" The empty Draft '{request.DraftName}' could not be discarded; discard it with discard-draft.";
            return changed
                ? Refused(RefusalCodes.LexiconDocumentChangedSincePreview, FailureReason.Refused,
                    "The project changed between the preview and the stage, so no entries were staged; run the import again." + leftover,
                    ("draftName", request.DraftName))
                : CommandOutcome<LexiconDocumentImportResponse>.Refused(staged.Refusal!);
        }
        return CommandOutcome<LexiconDocumentImportResponse>.Success(Summary(document, plan, "staged", created.Value, offset, limit));
    }

    private static LexiconDocumentImportResponse Summary(LexiconDocument document, Plan plan, string mode, DraftCreatedResponse? draft,
        int offset, int limit)
    {
        var page = plan.Unmapped.Skip(offset).Take(limit).ToList();
        return new(mode, document.GrammarName, document.Entries.Count, plan.Entries.Count, plan.Identical, plan.Superseded,
            plan.Unmapped.Count, page, document.SourceGrammarFingerprint, ResultPaging.NextCursor(offset, page.Count, plan.Unmapped.Count),
            draft?.DraftName, draft?.ProposalId)
        {
            NearMatchCount = plan.NearMatches is { Count: > 0 } ? plan.NearMatches.Count : null,
            NearMatches = plan.NearMatches is { Count: > 0 } near ? near.Take(LexiconDocumentImportResponse.ListedNearMatchLimit).ToArray() : null,
        };
    }

    /// <summary>Runs between the preview and the stage; a test changes the project here.</summary>
    internal static readonly TestHook<Action> BeforeStage = new();

    private static Plan PlanFor(LcmCache cache, LexiconDocument document)
    {
        var services = cache.ServiceLocator;
        var vernacular = services.WritingSystems.DefaultVernacularWritingSystem.Id;
        var analysis = document.GlossLanguage is null
            ? services.WritingSystems.DefaultAnalysisWritingSystem
            : services.WritingSystems.AnalysisWritingSystems.FirstOrDefault(ws => ws.Id == document.GlossLanguage);
        var signatures = document.Signatures.ToDictionary(signature => signature.Id, StringComparer.Ordinal);
        var planned = new List<PendingEntry>();
        var lookup = new EntryLookup();
        var nearMatches = new List<LexiconDocumentNearMatch>();
        var stem = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem);
        var entries = new List<Planned>();
        var unmapped = new List<LexiconDocumentUnmapped>();
        var identical = 0;
        var superseded = 0;
        foreach (var entry in document.Entries)
        {
            void Skip(string reason) => unmapped.Add(new(entry.Id, entry.Stem, reason));
            if (entry.State.ValueKind == JsonValueKind.Object)
            {
                if (entry.State.TryGetProperty("superseded", out _)) { superseded++; continue; }
                Skip("The stem is inactive in the lexicon: " + entry.State.GetProperty("inactive").GetProperty("diagnostics").GetRawText());
                continue;
            }
            var guid = LexiconDocumentReader.EntryGuid(entry.Id);
            if (services.GetInstance<ICmObjectRepository>().TryGetObject(guid, out var existing))
            {
                if (existing is ILexEntry) { identical++; continue; }
                return new(entries, identical, superseded, unmapped, (entry.Id, existing.ClassName));
            }
            if (entry.Stem.Length == 0) { Skip("The stem is empty."); continue; }
            if (entry.Gloss.Length == 0) { Skip("The stem has no gloss, and a new entry needs one."); continue; }
            if (analysis is null) { Skip($"The gloss language '{document.GlossLanguage}' is not an analysis writing system of the project."); continue; }
            if (entry.Signatures.Count != 1 || !signatures.TryGetValue(entry.Signatures[0], out var signature))
            { Skip("The stem names " + (entry.Signatures.Count == 1 ? "a class signature the document does not define." : $"{entry.Signatures.Count} class signatures; a stem needs exactly one.")); continue; }
            if (Msa(cache, signature) is not { } msa) { Skip(MsaFailure(cache, signature)); continue; }
            var intent = new AuthorLexicalEntryIntent(entry.Stem, vernacular, stem, entry.Gloss, analysis.Id, msa.Msa);
            // A whole-analysis repeat is skipped; a near-match is staged and reported.
            var matches = DuplicateEntryGuard.Matches(cache, intent, guid, planned, _ => null, lookup);
            if (matches.Any(match => match.Identical)) { identical++; continue; }
            planned.Add(DuplicateEntryGuard.PendingOf(intent, guid, "the document"));
            nearMatches.AddRange(matches.Select(match => new LexiconDocumentNearMatch(entry.Id, entry.Stem,
                CanonicalId.FromGuid(match.Entry).Value, match.Origin, string.Join(", ", match.Differs))));
            entries.Add(new(guid, intent));
        }
        return new(entries, identical, superseded, unmapped, NearMatches: nearMatches);
    }

    private sealed record Mapped(CanonicalId Category, LexicalEntryMsa Msa);

    private static Mapped? Msa(LcmCache cache, ClassSignature signature) => Resolve(cache, signature, out _);

    private static string MsaFailure(LcmCache cache, ClassSignature signature)
    {
        Resolve(cache, signature, out var reason);
        return reason!;
    }

    private static Mapped? Resolve(LcmCache cache, ClassSignature signature, out string? reason)
    {
        reason = null;
        var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        if (signature.Pos is null) { reason = "The class has no part of speech."; return null; }
        if (!Guid.TryParse(signature.Pos.Id, out var posGuid) || !objects.TryGetObject(posGuid, out var found) || found is not IPartOfSpeech pos)
        { reason = $"The class's part of speech '{signature.Pos.Label}' ({signature.Pos.Id}) is not a part of speech of the project."; return null; }
        if (signature.Features.FirstOrDefault(feature => feature.Feature.Id != "__pos__") is { } extra)
        { reason = $"The class carries the feature '{extra.Feature.Label}', which Motif does not import yet."; return null; }
        CanonicalId? inflectionClass = null;
        var exceptions = new List<CanonicalId>();
        foreach (var mpr in signature.Mpr)
        {
            if (!Guid.TryParse(mpr.Id, out var guid) || !objects.TryGetObject(guid, out var target))
            { reason = $"The class's feature '{mpr.Label}' ({mpr.Id}) is not an object of the project."; return null; }
            if (target is IMoInflClass inflection)
            {
                if (inflectionClass is not null) { reason = "The class names more than one inflection class."; return null; }
                if (!pos.AllInflectionClasses.Contains(inflection))
                { reason = $"The inflection class '{mpr.Label}' does not belong to the part of speech '{signature.Pos.Label}'."; return null; }
                inflectionClass = CanonicalId.FromGuid(guid);
            }
            else if (target is ICmPossibility possibility && ObjectMarks.IsExceptionFeature(cache, possibility))
                exceptions.Add(CanonicalId.FromGuid(guid));
            else
            { reason = $"The class's feature '{mpr.Label}' is neither an inflection class nor an exception feature."; return null; }
        }
        var category = CanonicalId.FromGuid(posGuid);
        return new(category, new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category, InflectionClass: inflectionClass,
            ExceptionFeatures: exceptions.Count == 0 ? null : exceptions));
    }

    private static CommandOutcome<LexiconDocumentImportResponse> Refused(string code, FailureReason reason, string message,
        params (string Name, string Value)[] facts) =>
        CommandOutcome<LexiconDocumentImportResponse>.Refused(new Refusal(code, reason, message,
            facts.ToDictionary(fact => fact.Name, fact => fact.Value)));
}
