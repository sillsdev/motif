using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using System.Globalization;
using System.Xml;

namespace SIL.Motif.Host.Store;

/// <summary>Why Motif could not choose or store a machine-local project tag.</summary>
public enum ProjectTagProblem
{
    /// <summary>A candidate does not follow the tag rules.</summary>
    Invalid,

    /// <summary>A candidate is already assigned to another Known project.</summary>
    Taken,

    /// <summary>The project's vernacular language could not be determined.</summary>
    Unavailable,

}

/// <summary>A project tag could not be assigned in Motif's machine-local registry.</summary>
public sealed class ProjectTagException : Exception
{
    /// <summary>Builds a refusal that gives the person the project-tag command to resolve it.</summary>
    public ProjectTagException(
        ProjectTagProblem problem, string tag, string projectPath, string? collidingProjectPath = null)
        : base(MessageFor(problem, tag, projectPath, collidingProjectPath))
    {
        Problem = problem;
        Tag = tag;
        CollidingProjectPath = collidingProjectPath;
    }

    /// <summary>The Known project that already holds the tag, when the refusal is a collision and it is known.</summary>
    public string? CollidingProjectPath { get; }

    /// <summary>The tag-selection problem that caused the refusal.</summary>
    public ProjectTagProblem Problem { get; }

    /// <summary>The candidate tag, or the empty string when no candidate could be read.</summary>
    public string Tag { get; }

    private static string MessageFor(
        ProjectTagProblem problem, string tag, string projectPath, string? collidingProjectPath)
    {
        var guidance = $"Set a tag for this project with: motif project tag --set <new-tag> --project \"{projectPath}\".";
        return problem switch
        {
            ProjectTagProblem.Invalid => $"The project tag '{tag}' is invalid. {ProjectTags.RulesText} {guidance}",
            ProjectTagProblem.Taken => collidingProjectPath is null
                ? $"The project tag '{tag}' is already used by another Known project. {guidance} " +
                  $"Or use a separate {MotifSettings.WorkerRoot.Name} for this project."
                : $"The project tag '{tag}' is already used by the Known project \"{collidingProjectPath}\", so Motif " +
                  $"cannot assign it to \"{projectPath}\". {guidance} " +
                  $"To free '{tag}', reassign the other project with: motif project tag --set <new-tag> --project \"{collidingProjectPath}\", " +
                  $"or use a separate {MotifSettings.WorkerRoot.Name}.",
            ProjectTagProblem.Unavailable => $"Motif could not determine this project's vernacular language code. {guidance}",
            _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, null),
        };
    }
}

/// <summary>Validates project tags and chooses a default for a newly Known project.</summary>
public static class ProjectTags
{
    /// <summary>The longest accepted tag.</summary>
    public const int MaxLength = 10;

    /// <summary>Rules shown when a person must choose a tag.</summary>
    public const string RulesText =
        "A project tag starts with a lowercase letter, uses lowercase letters, digits and '-', and is at most 10 characters.";

    /// <summary>Returns whether a tag follows the lowercase project-tag rules.</summary>
    public static bool IsValid(string? tag)
    {
        if (string.IsNullOrEmpty(tag) || tag.Length > MaxLength || !IsLowerLetter(tag[0])) return false;
        foreach (var character in tag)
            if (!IsLowerLetter(character) && !char.IsAsciiDigit(character) && character != '-') return false;
        return true;
    }

    /// <summary>Chooses the language code or, after a collision, the project-folder name (lowercased to the tag alphabet and numbered when that clashes).</summary>
    /// <param name="fullFwDataPath">The full path of the project's FieldWorks data file.</param>
    /// <param name="isTaken">Checks whether a Known project already uses a candidate.</param>
    /// <exception cref="ProjectTagException">The language or fallback candidate cannot be assigned.</exception>
    public static string Default(string fullFwDataPath, Func<string, bool> isTaken) =>
        Default(fullFwDataPath, fullFwDataPath, isTaken);

    /// <summary>Chooses a default tag from one file's language and another path's folder, for a project not yet written.</summary>
    /// <param name="languagePath">The saved project file whose vernacular language gives the language code.</param>
    /// <param name="folderPath">The project path whose folder name is the fallback candidate.</param>
    /// <param name="isTaken">Checks whether a Known project already uses a candidate.</param>
    /// <exception cref="ProjectTagException">The language or fallback candidate cannot be assigned.</exception>
    public static string Default(string languagePath, string folderPath, Func<string, bool> isTaken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentNullException.ThrowIfNull(isTaken);

        var fullPath = MachineScope.FullPath(folderPath);
        var languageCode = LanguageCodeFrom(ReadMainVernacular(MachineScope.FullPath(languagePath)));
        return DefaultForLanguage(languageCode, fullPath, isTaken);
    }

    /// <summary>
    /// Chooses a free tag for a project: <see cref="Default(string, string, Func{string, bool})"/>, and when that finds
    /// the language code and the folder name both taken, the language code numbered (<c>swh-2</c>, <c>swh-3</c>).
    /// </summary>
    /// <exception cref="ProjectTagException">The source has no usable language code, the folder yields no valid tag, or no numbered tag is free.</exception>
    public static string DefaultFree(string languagePath, string folderPath, Func<string, bool> isTaken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentNullException.ThrowIfNull(isTaken);

        var fullPath = MachineScope.FullPath(folderPath);
        var languageCode = LanguageCodeFrom(ReadMainVernacular(MachineScope.FullPath(languagePath)));
        try { return DefaultForLanguage(languageCode, fullPath, isTaken); }
        catch (ProjectTagException exception) when (exception.Problem == ProjectTagProblem.Taken && languageCode is not null)
        {
            for (var number = 2; number < 1000; number++)
            {
                var candidate = languageCode + "-" + number.ToString(CultureInfo.InvariantCulture);
                if (!isTaken(candidate)) return candidate;
            }
            throw;
        }
    }

    private static string DefaultForLanguage(string? languageCode, string fullPath, Func<string, bool> isTaken)
    {
        if (languageCode is null)
            throw new ProjectTagException(ProjectTagProblem.Unavailable, string.Empty, fullPath);
        if (!IsValid(languageCode))
            throw new ProjectTagException(ProjectTagProblem.Invalid, languageCode, fullPath);
        if (!isTaken(languageCode)) return languageCode;

        var folderName = Path.GetFileName(Path.GetDirectoryName(fullPath)) ?? string.Empty;
        if (IsValid(folderName))
        {
            if (isTaken(folderName))
                throw new ProjectTagException(ProjectTagProblem.Taken, folderName, fullPath);
            return folderName;
        }

        var stem = Normalize(folderName);
        if (stem.Length == 0 || !IsLowerLetter(stem[0]))
            throw new ProjectTagException(ProjectTagProblem.Invalid, folderName, fullPath);
        if (!isTaken(stem)) return stem;
        for (var number = 2; number < 1000; number++)
        {
            var suffix = number.ToString(CultureInfo.InvariantCulture);
            var candidate = stem[..Math.Min(stem.Length, MaxLength - suffix.Length)].TrimEnd('-') + suffix;
            if (!isTaken(candidate)) return candidate;
        }
        throw new ProjectTagException(ProjectTagProblem.Taken, stem, fullPath);
    }

    /// <summary>Lowercases a folder name into the tag alphabet and cuts it to the tag length.</summary>
    private static string Normalize(string folderName)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var character in folderName.ToLowerInvariant())
        {
            if (IsLowerLetter(character) || char.IsAsciiDigit(character)) builder.Append(character);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var text = builder.ToString().TrimEnd('-');
        return text.Length > MaxLength ? text[..MaxLength].TrimEnd('-') : text;
    }

    private static string? LanguageCodeFrom(string? writingSystemTag)
    {
        if (string.IsNullOrWhiteSpace(writingSystemTag)) return null;
        var language = writingSystemTag.Trim().Split('-', '_')[0].ToLowerInvariant();
        if (language.Length == 2)
        {
            try
            {
                language = CultureInfo.GetCultureInfo(language).ThreeLetterISOLanguageName.ToLowerInvariant();
            }
            catch (CultureNotFoundException)
            {
                return null;
            }
        }

        if (language.Length != 3 || !language.All(IsLowerLetter)) return null;
        return StringComparer.Ordinal.Compare(language, "qaa") >= 0 &&
               StringComparer.Ordinal.Compare(language, "qtz") <= 0 ? null : language;
    }

    private static string? ReadMainVernacular(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.SequentialScan);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            });
            var inLanguageProject = false;
            var inVernaculars = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "rt")
                    inLanguageProject = reader.GetAttribute("class") == "LangProject";
                else if (inLanguageProject && reader.NodeType == XmlNodeType.Element && reader.LocalName == "CurVernWss")
                    inVernaculars = true;
                else if (inVernaculars && reader.NodeType == XmlNodeType.Element && reader.LocalName == "Uni")
                    return reader.ReadElementContentAsString().Split(
                        [' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                else if (inVernaculars && reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "CurVernWss")
                    return null;
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return null;
        }
        return null;
    }

    private static bool IsLowerLetter(char character) => character is >= 'a' and <= 'z';
}
