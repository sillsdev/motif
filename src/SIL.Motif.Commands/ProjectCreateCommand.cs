using SIL.Motif.Host;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Projection;
using System.Globalization;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.WritingSystems;

namespace SIL.Motif.Commands;

/// <summary>
/// Creates a FieldWorks project with an empty grammar, one vernacular and one analysis writing system, so a grammar can be
/// built from nothing through Proposals.
/// </summary>
/// <remarks>
/// <para>
/// The project holds no phonemes, lexicon or texts: everything after creation goes through Proposals. The template's
/// word (<c>#</c>) and morpheme (<c>+</c>) boundary markers stay, because without <c>+</c> the parser cannot compile the
/// grammar at all; with them a new project can be Assessed (every word unanalysed) before its first Proposal.
/// </para>
/// <para>
/// Word-forming characters go into the vernacular writing system's LDML <c>main</c> character set, which FieldWorks
/// and Motif's corpus tokeniser both consult before Unicode's letter classes; letters stay word-forming without it.
/// The command never overwrites: an existing project folder is refused, and a failed creation removes the folder it
/// made. A folder a stopped creation left, with no <c>.fwdata</c> in it, is not a project and is used again.
/// </para>
/// </remarks>
public static class ProjectCreateCommand
{
    /// <summary>The analysis writing system a request without one gets.</summary>
    public const string DefaultAnalysisTag = "en";

    private static readonly char[] PortableInvalidNameCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Creates the project with the default loader.</summary>
    public static CommandOutcome<ProjectCreatedResponse> Create(ProjectCreateRequest request) =>
        Create(request, new FwDataProjectLoader());

    /// <summary>Creates the project with an explicit loader for controlled callers.</summary>
    public static CommandOutcome<ProjectCreatedResponse> Create(ProjectCreateRequest request, FwDataProjectLoader loader)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(loader);

        if (!IsPortableProjectName(request.Name))
            return Refused("project-create.invalid-name", FailureReason.InvalidArgument,
                "A project name must be non-empty, must not start or end with a space or end with a dot, and must not " +
                "contain < > : \" / \\ | ? * or control characters, or be a reserved device name such as CON.",
                ("name", request.Name));
        var rawAnalysisTag = string.IsNullOrWhiteSpace(request.AnalysisTag) ? DefaultAnalysisTag : request.AnalysisTag.Trim();
        var rawVernacularTag = request.VernacularTag?.Trim() ?? "";
        if (!TryResolveWritingSystemTag(rawVernacularTag, out var vernacularTag, out var vernacularIso3Code))
            return Refused(RefusalCodes.ProjectCreateInvalidWritingSystem, FailureReason.InvalidArgument,
                $"'{rawVernacularTag}' is not a valid BCP 47 language tag for the vernacular writing system.",
                ("vernacular", rawVernacularTag));
        if (!TryResolveWritingSystemTag(rawAnalysisTag, out var analysisTag, out _))
            return Refused(RefusalCodes.ProjectCreateInvalidWritingSystem, FailureReason.InvalidArgument,
                $"'{rawAnalysisTag}' is not a valid BCP 47 language tag for the analysis writing system.",
                ("analysis", rawAnalysisTag));
        if (string.Equals(vernacularTag, analysisTag, StringComparison.OrdinalIgnoreCase))
            return Refused(RefusalCodes.ProjectCreateInvalidWritingSystem, FailureReason.InvalidArgument,
                "The vernacular and analysis writing systems must differ.", ("vernacular", vernacularTag));
        if (!TryReadAbbreviation(request.VernacularAbbreviation, out var explicitAbbreviation))
            return Refused(RefusalCodes.ProjectCreateInvalidAbbreviation, FailureReason.InvalidArgument,
                "The vernacular writing-system abbreviation must be non-empty and must not contain control characters.",
                ("abbreviation", request.VernacularAbbreviation));
        var vernacularAbbreviation = explicitAbbreviation ?? vernacularIso3Code;
        if (!TryReadWordForming(request.WordFormingCharacters, out var wordForming, out var badCharacter))
            return Refused("project-create.invalid-word-forming", FailureReason.InvalidArgument,
                "Word-forming characters must be single, visible characters; whitespace and control characters " +
                "cannot form words.", ("character", badCharacter));

        string parentFolder;
        string projectFolder;
        string fwDataPath;
        try
        {
            parentFolder = MachineScope.FullPath(request.ParentFolder);
            projectFolder = Path.Combine(parentFolder, request.Name);
            fwDataPath = Path.Combine(projectFolder, request.Name + ".fwdata");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return Refused("project-create.invalid-folder", FailureReason.InvalidArgument, "The project folder is invalid.",
                ("folder", request.ParentFolder), ("exceptionDetail", exception.Message));
        }
        if (!Directory.Exists(parentFolder))
            return Refused("project-create.folder-not-found", FailureReason.NotFound,
                $"The folder '{Path.GetFileName(Path.TrimEndingDirectorySeparator(parentFolder))}' does not exist. Create it first, or name an existing folder.",
                ("folder", parentFolder));
        if (File.Exists(projectFolder) || Directory.Exists(projectFolder) && !IsStoppedCreation(projectFolder))
            return Refused("project-create.exists", FailureReason.Refused,
                $"'{Path.GetFileName(projectFolder)}' already exists. Motif never overwrites a project; choose another name or folder.",
                ("projectFolder", projectFolder));

        // The lease on the new project file is what stops two creates of one name from both passing the check above.
        Directory.CreateDirectory(projectFolder);
        var lease = ProjectApplyLease.TryAcquire(fwDataPath);
        if (lease is null) return CommandOutcome<ProjectCreatedResponse>.Refused(ProjectLeaseRefusal.Busy(fwDataPath));
        try
        {
            if (File.Exists(fwDataPath))
                return Refused("project-create.exists", FailureReason.Refused,
                    $"'{Path.GetFileName(projectFolder)}' already exists. Motif never overwrites a project; choose another name or folder.",
                    ("projectFolder", projectFolder));
            // A creation that was stopped left no project, only what it had built so far.
            if (IsStoppedCreation(projectFolder)) EmptyUnderLease(projectFolder);
            loader.CreateProject(fwDataPath, vernacularTag, analysisTag, lease, cache =>
            {
                ConfigureVernacular(cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem,
                    request.VernacularName, vernacularAbbreviation, wordForming);
                var morphology = cache.LangProject.MorphologicalDataOA;
                morphology.ParserParameters = ActiveParserParameters.Write(
                    morphology.ParserParameters, ActiveParserParameters.HermitCrab);
            });
            return Verify(loader, fwDataPath, request.Name, wordFormingRequested: wordForming.Count > 0);
        }
        catch (ProjectWritingSystemsUnavailableException)
        {
            // A setup problem still leaves nothing behind, so the same name can be created once it is fixed.
            RemoveCreatedFolder(projectFolder, lease);
            throw;
        }
        catch (Exception exception)
        {
            RemoveCreatedFolder(projectFolder, lease);
            return Refused("project-create.failed", FailureReason.Refused,
                "LibLCM could not create the project, and Motif removed what it had written.",
                ("projectFolder", projectFolder), ("exceptionDetail", exception.Message));
        }
        finally { lease.Dispose(); }
    }

    private static bool IsStoppedCreation(string projectFolder) =>
        Directory.Exists(Path.Combine(projectFolder, FwDataProjectLoader.CreationStagingFolder)) &&
        !Directory.EnumerateFiles(projectFolder, "*.fwdata").Any();

    private static void ConfigureVernacular(CoreWritingSystemDefinition vernacular, string? name,
        string? abbreviation, IReadOnlyList<string> wordForming)
    {
        if (!string.IsNullOrWhiteSpace(name))
            vernacular.Language = new LanguageSubtag(vernacular.Language, name.Trim());
        if (!string.IsNullOrWhiteSpace(abbreviation))
            vernacular.Abbreviation = abbreviation.Trim();
        if (wordForming.Count == 0) return;
        if (!vernacular.CharacterSets.TryGet("main", out var main))
        {
            main = new CharacterSetDefinition("main");
            vernacular.CharacterSets.Add(main);
        }
        foreach (var character in wordForming)
            if (!main.Characters.Contains(character)) main.Characters.Add(character);
    }

    private static CommandOutcome<ProjectCreatedResponse> Verify(FwDataProjectLoader loader, string fwDataPath, string name,
        bool wordFormingRequested)
    {
        using var cache = loader.LoadCache(fwDataPath);
        var writingSystems = cache.ServiceLocator.WritingSystems;
        var vernacular = writingSystems.DefaultVernacularWritingSystem;
        var analysis = writingSystems.DefaultAnalysisWritingSystem;
        var wordForming = vernacular.CharacterSets.TryGet("main", out var main)
            ? main.Characters.ToArray()
            : [];
        var notice = !wordFormingRequested && wordForming.Length > 0
            ? $"Word-forming characters {string.Join(" ", wordForming)} were taken from the stored writing system '{vernacular.LanguageTag}'. " +
              "To start clean, pass --word-forming or set MOTIF_WRITING_SYSTEM_REPOSITORY_PATH to an empty folder."
            : null;
        var vernacularName = string.IsNullOrEmpty(vernacular.Language?.Name)
            ? vernacular.LanguageTag
            : vernacular.Language.Name;
        var vernacularAbbreviation = string.IsNullOrEmpty(vernacular.Abbreviation)
            ? null
            : vernacular.Abbreviation;
        return CommandOutcome<ProjectCreatedResponse>.Success(new ProjectCreatedResponse(
            fwDataPath, name, vernacular.LanguageTag, vernacularName,
            wordForming, analysis.LanguageTag, SemanticDomainsNotes.Licence)
        {
            VernacularAbbreviation = vernacularAbbreviation,
            WordFormingNotice = notice,
        });
    }

    internal static bool TryResolveWritingSystemTag(string raw, out string bcp47Tag, out string? iso3Code)
    {
        bcp47Tag = raw;
        iso3Code = null;
        if (IetfLanguageTag.IsValid(raw)) return true;
        if (StandardSubtags.TryGetLanguageFromIso3Code(raw, out var language) && IetfLanguageTag.IsValid(language.Code))
        {
            bcp47Tag = language.Code;
            iso3Code = language.Iso3Code;
            return true;
        }
        return false;
    }

    internal static bool TryReadAbbreviation(string? raw, out string? abbreviation)
    {
        abbreviation = null;
        if (raw is null) return true;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl)) return false;
        abbreviation = trimmed;
        return true;
    }

    internal static bool IsPortableProjectName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name != name.Trim() || name.EndsWith('.')) return false;
        if (name.IndexOfAny(PortableInvalidNameCharacters) >= 0 || name.Any(char.IsControl)) return false;
        var stem = name.Split('.')[0];
        return !ReservedDeviceNames.Contains(stem);
    }

    internal static bool TryReadWordForming(string? raw, out IReadOnlyList<string> characters, out string? bad)
    {
        var result = new List<string>();
        characters = result;
        bad = null;
        if (string.IsNullOrEmpty(raw)) return true;
        var elements = StringInfo.GetTextElementEnumerator(raw.Normalize(NormalizationForm.FormC));
        while (elements.MoveNext())
        {
            var element = (string)elements.Current;
            var runes = element.EnumerateRunes().ToArray();
            if (runes.Length != 1 || Rune.IsWhiteSpace(runes[0]) || Rune.IsControl(runes[0]))
            {
                bad = element;
                return false;
            }
            if (!result.Contains(element, StringComparer.Ordinal)) result.Add(element);
        }
        return true;
    }

    // Contents go under the lease and the folder only if empty, so a create that raced in keeps its project.
    private static void RemoveCreatedFolder(string projectFolder, ProjectApplyLease lease)
    {
        EmptyUnderLease(projectFolder);
        ReleaseAndRemoveIfEmpty(projectFolder, lease);
    }

    internal static void EmptyUnderLease(string projectFolder)
    {
        try
        {
            if (Directory.Exists(projectFolder))
                foreach (var entry in Directory.EnumerateFileSystemEntries(projectFolder).Where(entry => !ProjectApplyLease.IsLeaseFile(Path.GetFileName(entry))).ToArray())
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The refusal still names the folder, so a leftover one is visible rather than silent.
        }
    }

    internal static void ReleaseAndRemoveIfEmpty(string projectFolder, ProjectApplyLease lease) =>
        ReleaseAndRemoveIfEmpty(projectFolder, lease, beforeLockFilesDeleted: null, afterLockFilesDeleted: null);

    internal static void ReleaseAndRemoveIfEmpty(string projectFolder, ProjectApplyLease lease,
        Action? beforeLockFilesDeleted, Action? afterLockFilesDeleted = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.ReleaseAndRemoveFolderIfEmpty(projectFolder, beforeLockFilesDeleted, afterLockFilesDeleted);
    }

    private static CommandOutcome<ProjectCreatedResponse> Refused(
        string code, FailureReason reason, string message, params (string Key, string? Value)[] facts)
    {
        var factMap = facts.Where(fact => fact.Value is not null)
            .ToDictionary(fact => fact.Key, fact => fact.Value!, StringComparer.Ordinal);
        return CommandOutcome<ProjectCreatedResponse>.Refused(new Refusal(code, reason, message, factMap));
    }
}
