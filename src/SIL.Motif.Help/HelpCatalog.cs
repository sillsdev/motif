using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIL.Motif.Help;

/// <summary>The type of item described by the shared Help content.</summary>
public enum HelpEntryKind
{
    /// <summary>A released command available from the CLI.</summary>
    Command,

    /// <summary>A user interface control identified by its AutomationId.</summary>
    Ui,

    /// <summary>A product term defined in the shared glossary.</summary>
    Term,

    /// <summary>A user Guide page, including nested agent and Learn pages.</summary>
    Guide,
}

/// <summary>A localized Help entry with its stable code, presentation fields, optional page, and online route.</summary>
/// <param name="Kind">The kind of command, interface control, glossary term, or Guide.</param>
/// <param name="Code">The stable item code; Guide codes retain their slash-separated hierarchy.</param>
/// <param name="Slug">The route slug; Guide slugs retain their slash-separated hierarchy.</param>
/// <param name="Title">The short human-readable heading.</param>
/// <param name="Description">The short explanation shown in lists and summaries.</param>
/// <param name="Source">The recorded origin of the localized prose.</param>
/// <param name="HelpPage">The optional full Markdown page.</param>
/// <param name="Url">The online documentation route for this entry.</param>
/// <param name="Fields">
/// For a composing command, what each argument of its intent means, keyed by wire name; null for every other entry.
/// </param>
/// <param name="Goals">
/// For a composing command, example goals a linguist might have that it serves, in plain words; null for every
/// other entry.
/// </param>
/// <param name="Guides">
/// For a composing command, the encoding guide topics to read before using it (for example <c>nasal-assimilation</c>);
/// null when it names none.
/// </param>
/// <param name="Redirect">
/// For a composing command, at most three sentences in the shape "Use only if ...; otherwise use ...", saying when it is
/// the right choice, what to use instead, and what a repeated pattern of its use points to; null when it names none.
/// </param>
public sealed record HelpEntry(
    HelpEntryKind Kind,
    string Code,
    string Slug,
    string Title,
    string Description,
    string Source,
    string? HelpPage,
    string Url,
    IReadOnlyDictionary<string, string>? Fields = null,
    IReadOnlyList<string>? Goals = null,
    IReadOnlyList<string>? Guides = null,
    string? Redirect = null)
{
    private PageSlot _page = new(HelpPage);

    /// <summary>Creates an entry whose page body is read from its embedded resource the first time it is asked for.</summary>
    internal HelpEntry(
        HelpEntryKind kind, string code, string slug, string title, string description, string source,
        Func<string?> readPage, string url, IReadOnlyDictionary<string, string>? fields, IReadOnlyList<string>? goals,
        IReadOnlyList<string>? guides, string? redirect)
        : this(kind, code, slug, title, description, source, (string?)null, url, fields, goals, guides, redirect) =>
        _page = new PageSlot(readPage);

    /// <summary>The optional full Markdown page, read on first use.</summary>
    public string? HelpPage
    {
        get => _page.Value;
        init => _page = new PageSlot(value);
    }

    /// <summary>The one-line nudge naming this entry's encoding guides, worded for the CLI, or null when it has none.</summary>
    public string? GuideLine => Guides is { Count: > 0 }
        ? "Research first: read encoding guide " + string.Join(", ", Guides) +
            " (motif help guide:encoding/<topic> --full) and check best practice before adding rules."
        : null;

    /// <summary>The shorter nudge for MCP tool descriptions, naming the motif_guide topics, or null when there are none.</summary>
    public string? McpGuideLine => Guides is { Count: > 0 }
        ? "Research first: motif_guide topic " + string.Join(" or ", Guides) + "; check best practice."
        : null;

    /// <summary>The MCP guide line and the redirect joined for a tool description, or null when neither exists.</summary>
    public string? McpCallout => McpGuideLine is null ? Redirect : Redirect is null ? McpGuideLine : McpGuideLine + " " + Redirect;
}

/// <summary>A Subject a composer can serve, with the words that name it for a person.</summary>
/// <param name="Id">The kebab-case Subject id.</param>
/// <param name="Title">The short heading.</param>
/// <param name="Description">One sentence saying what kind of linguistic work the Subject covers.</param>
/// <param name="HelpPage">
/// The Subject's full page in plain CommonMark: what the work needs, in which order, and the usual pitfalls; null
/// when the Subject has none.
/// </param>
/// <param name="Terms">
/// Distinctive words and phrases a person uses for the Subject, which a composer search routes a goal by.
/// </param>
public sealed record SubjectHelp(
    string Id, string Title, string Description, string? HelpPage = null, IReadOnlyList<string>? Terms = null)
{
    private PageSlot _page = new(HelpPage);

    /// <summary>Creates a Subject whose page is read from its embedded resource the first time it is asked for.</summary>
    internal SubjectHelp(string id, string title, string description, Func<string?> readPage, IReadOnlyList<string>? terms)
        : this(id, title, description, (string?)null, terms) => _page = new PageSlot(readPage);

    /// <summary>The Subject's full page, read on first use.</summary>
    public string? HelpPage
    {
        get => _page.Value;
        init => _page = new PageSlot(value);
    }
}

/// <summary>Loads embedded Motif Help content and resolves its stable cross-links and documentation URLs.</summary>
public sealed class HelpCatalog
{
    private const string EnglishLocale = "en";
    private const string SiteRootValue = "https://motif-docs.pages.dev";
    private static readonly ResourceManager InterfaceTitles = new(
        "SIL.Motif.Help.InterfaceTitles.InterfaceTitles", typeof(HelpCatalog).Assembly);
    private static readonly Regex HelpLinkPattern = new(
        @"\]\((?<kind>cmd|term|ui|guide):(?<code>[^)]+)\)", RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownInlineLinkPattern = new(
        @"\[(?<text>[^\]]+)\]\([^)]+\)", RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownMarksPattern = new(@"[*_`]", RegexOptions.CultureInvariant);
    private readonly Dictionary<(HelpEntryKind Kind, string Code), HelpEntry> _byCode;
    private readonly Lazy<IReadOnlyList<HelpEntry>> _guides;
    private readonly Lazy<IReadOnlyList<HelpEntry>> _entries;
    private readonly Lazy<Dictionary<string, HelpEntry>> _guideByCode;

    private readonly IReadOnlyDictionary<string, string> _refusalWhy;

    private HelpCatalog(
        string locale, IReadOnlyList<HelpEntry> entries, Func<IReadOnlyList<HelpEntry>> readGuides,
        IReadOnlyDictionary<string, string> refusalWhy, IReadOnlyList<SubjectHelp> subjects)
    {
        Subjects = subjects;
        _refusalWhy = refusalWhy;
        Locale = locale;
        _byCode = entries.ToDictionary(entry => (entry.Kind, entry.Code));
        // Guide titles come from the page text, so the Guide entries are built when first asked for.
        _guides = new Lazy<IReadOnlyList<HelpEntry>>(readGuides);
        _guideByCode = new Lazy<Dictionary<string, HelpEntry>>(() => _guides.Value.ToDictionary(entry => entry.Code));
        _entries = new Lazy<IReadOnlyList<HelpEntry>>(() => entries.Concat(_guides.Value).ToArray());
    }

    /// <summary>The root used for links to the Motif documentation site.</summary>
    public static string SiteRoot => SiteRootValue;

    /// <summary>The selected two-letter locale code.</summary>
    public string Locale { get; }

    /// <summary>Every composer Subject with its title and description, in id order.</summary>
    public IReadOnlyList<SubjectHelp> Subjects { get; }

    /// <summary>All command, interface, glossary, and Guide entries in stable kind and code order.</summary>
    public IReadOnlyList<HelpEntry> Entries => _entries.Value;

    /// <summary>Loads the selected culture, using English for each missing metadata field and page.</summary>
    /// <param name="culture">The requested culture, or the current UI culture when omitted.</param>
    public static HelpCatalog Load(CultureInfo? culture = null)
    {
        var selectedCulture = culture ?? CultureInfo.CurrentUICulture;
        var locale = selectedCulture.TwoLetterISOLanguageName;
        if (string.IsNullOrWhiteSpace(locale) || locale == "iv")
            locale = EnglishLocale;

        var entries = new List<HelpEntry>();
        foreach (var kind in Enum.GetValues<HelpEntryKind>())
        {
            if (kind == HelpEntryKind.Guide)
                continue;

            var english = ReadMetadata(EnglishLocale, kind);
            var localized = locale == EnglishLocale ? new Dictionary<string, Metadata>() : ReadMetadata(locale, kind);
            foreach (var code in english.Keys.Concat(localized.Keys).Distinct(StringComparer.Ordinal)
                         .Order(StringComparer.Ordinal))
            {
                english.TryGetValue(code, out var englishMetadata);
                localized.TryGetValue(code, out var localizedMetadata);
                var title = kind == HelpEntryKind.Ui
                    ? UiTitle(englishMetadata, localizedMetadata, selectedCulture)
                    : localizedMetadata?.Title ?? englishMetadata?.Title;
                var description = localizedMetadata?.Description ?? englishMetadata?.Description;
                var source = localizedMetadata?.Source ?? englishMetadata?.Source;
                description = description?.Replace("{subjects}", SIL.Motif.Contract.Query.Subjects.ReadSubjects.NameList(), StringComparison.Ordinal);
                if (title is null || description is null || source is null)
                    throw new InvalidDataException($"Help metadata for '{code}' is incomplete.");

                var slug = CreateSlug(code);
                var fields = MergeFields(englishMetadata?.Fields, localizedMetadata?.Fields);
                var goals = localizedMetadata?.Goals ?? englishMetadata?.Goals;
                entries.Add(new HelpEntry(
                    kind, code, slug, title, description, source,
                    () => ReadPage(locale, kind, code) ?? ReadPage(EnglishLocale, kind, code),
                    BuildUrl(locale, kind, slug), fields, goals, localizedMetadata?.Guides ?? englishMetadata?.Guides,
                    localizedMetadata?.Redirect ?? englishMetadata?.Redirect));
            }
        }

        return new HelpCatalog(
            locale, entries, () =>
            {
                // English has no localized pages to merge, so the index stands in for reading every page.
                if (locale == EnglishLocale)
                    return ReadGuideEntriesFromIndex(
                        ReadResource(GuideIndexResource)
                            ?? throw new InvalidDataException($"The Help Guide index '{GuideIndexResource}' is not embedded."),
                        selectedCulture);
                var localizedGuides = locale == EnglishLocale
                    ? Array.Empty<KeyValuePair<string, string>>()
                    : ReadGuidePages(locale);
                return BuildGuideEntries(
                    locale,
                    WithGeneratedShortcutPage(EnglishLocale, locale == EnglishLocale ? selectedCulture : null),
                    locale == EnglishLocale ? localizedGuides : WithGeneratedShortcutPage(locale, selectedCulture));
            },
            ReadRefusalWhy(locale), ReadSubjects(locale));
    }

    /// <summary>
    /// The sentence that says what a refusal code is missing and what satisfies it, or <see langword="null"/> when
    /// Help has none. A translation supplies the codes it has; English fills the rest.
    /// </summary>
    /// <param name="code">The exact refusal code, such as <c>baseline.missing</c>.</param>
    public string? RefusalWhy(string code) => _refusalWhy.GetValueOrDefault(code);

    /// <summary>Finds an entry by its kind and exact code.</summary>
    /// <param name="kind">The entry category.</param>
    /// <param name="code">The exact command name, AutomationId, glossary code, or hierarchical Guide code.</param>
    public HelpEntry? Find(HelpEntryKind kind, string code) => kind == HelpEntryKind.Guide
        ? _guideByCode.Value.GetValueOrDefault(code)
        : _byCode.GetValueOrDefault((kind, code));

    /// <summary>Returns the page Markdown for an entry, or <see langword="null"/> when it has no page.</summary>
    /// <param name="kind">The entry category.</param>
    /// <param name="code">The exact entry code.</param>
    public string? GetHelpPage(HelpEntryKind kind, string code) => Find(kind, code)?.HelpPage;

    /// <summary>Builds the online URL for an existing entry.</summary>
    /// <param name="kind">The entry category.</param>
    /// <param name="code">The exact entry code.</param>
    public string BuildUrl(HelpEntryKind kind, string code) =>
        Find(kind, code)?.Url ?? throw new ArgumentException($"No {KindCode(kind)} entry has code '{code}'.", nameof(code));

    /// <summary>Builds the online URL for a Walkthrough.</summary>
    /// <param name="id">The stable Walkthrough id.</param>
    public string BuildWalkthroughUrl(string id) =>
        SiteRoot + LocalePrefix(Locale) + "/guide/walkthroughs/" + Uri.EscapeDataString(id) + "/";

    /// <summary>Returns one diagnostic for each unresolved cmd, term, ui, or guide link in a Help page.</summary>
    public IReadOnlyList<string> ValidateLinks() => ValidateLinks(Entries);

    /// <summary>Builds Guide entries from English pages and any available localized pages.</summary>
    /// <param name="locale">The locale used to build online routes.</param>
    /// <param name="englishPages">The canonical Guide pages keyed by their hierarchical codes.</param>
    /// <param name="localizedPages">Translated Guide pages keyed by their hierarchical codes.</param>
    internal static IReadOnlyList<HelpEntry> BuildGuideEntries(
        string locale,
        IEnumerable<KeyValuePair<string, string>> englishPages,
        IEnumerable<KeyValuePair<string, string>> localizedPages)
    {
        var english = IndexGuidePages(englishPages, "English");
        if (english.Count == 0)
            throw new InvalidDataException("No English Guide pages are embedded in Help.");

        var localized = IndexGuidePages(localizedPages, locale);
        var entries = new List<HelpEntry>(english.Count);
        foreach (var (code, englishPage) in english.OrderBy(page => page.Key, StringComparer.Ordinal))
        {
            var englishMetadata = ReadGuideMetadata(englishPage);
            if (englishMetadata.Title is null || englishMetadata.Description is null)
                throw new InvalidDataException($"The English Guide page '{code}' needs a title and opening paragraph.");

            localized.TryGetValue(code, out var localizedPage);
            var localizedMetadata = localizedPage is null
                ? new GuideMetadata(null, null)
                : ReadGuideMetadata(localizedPage);
            var title = localizedMetadata.Title ?? englishMetadata.Title;
            var description = localizedMetadata.Description ?? englishMetadata.Description;
            var page = localizedPage ?? englishPage;
            var slug = code;
            entries.Add(new HelpEntry(
                HelpEntryKind.Guide,
                code,
                slug,
                title,
                description,
                "Guide Markdown",
                page,
                BuildUrl(locale, HelpEntryKind.Guide, slug)));
        }

        return entries;
    }

    /// <summary>The embedded English Guide index: each Guide's title and opening paragraph, so listing Guides reads no page.</summary>
    internal const string GuideIndexResource = "help/en/guide-index.json";

    /// <summary>The checked-in path of the Guide index, relative to the repository root.</summary>
    public const string GuideIndexPath = "src/SIL.Motif.Help/Content/en/guide-index.json";

    /// <summary>Renders the Guide index from the English Guide pages; the Generator writes it and a test pins it.</summary>
    public static string RenderGuideIndex()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            foreach (var (rawCode, markdown) in WithGeneratedShortcutPage(EnglishLocale, CultureInfo.GetCultureInfo(EnglishLocale)))
            {
                var code = ManifestResourceLookup.NormalizeName(rawCode);
                var metadata = ReadGuideMetadata(markdown);
                if (metadata.Title is null || metadata.Description is null)
                    throw new InvalidDataException($"The English Guide page '{code}' needs a title and opening paragraph.");
                writer.WriteStartObject(code);
                writer.WriteString("title", metadata.Title);
                writer.WriteString("description", metadata.Description);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static IReadOnlyList<HelpEntry> ReadGuideEntriesFromIndex(string indexJson, CultureInfo culture)
    {
        using var document = JsonDocument.Parse(indexJson);
        var entries = new List<HelpEntry>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var code = property.Name;
            entries.Add(new HelpEntry(
                HelpEntryKind.Guide, code, code,
                property.Value.GetProperty("title").GetString()!,
                property.Value.GetProperty("description").GetString()!,
                "Guide Markdown",
                () => code == "keyboard-shortcuts"
                    ? KeyboardShortcutCatalog.RenderHelpPage(culture)
                    : ReadResource($"help/{EnglishLocale}/guide/{code}.md"),
                BuildUrl(EnglishLocale, HelpEntryKind.Guide, code), null, null, null, null));
        }

        return entries;
    }

    /// <summary>Validates Help links against a supplied set of entries.</summary>
    /// <param name="entries">The entries that provide valid link targets.</param>
    internal static IReadOnlyList<string> ValidateLinks(IEnumerable<HelpEntry> entries)
    {
        var allEntries = entries.ToArray();
        var byCode = allEntries.ToDictionary(entry => (entry.Kind, entry.Code));
        var errors = new List<string>();
        foreach (var entry in allEntries.Where(entry => entry.HelpPage is not null))
        {
            foreach (Match match in HelpLinkPattern.Matches(entry.HelpPage!))
            {
                var kind = ParseKind(match.Groups["kind"].Value);
                var code = Uri.UnescapeDataString(match.Groups["code"].Value);
                if (!byCode.ContainsKey((kind, code)))
                    errors.Add($"{KindCode(entry.Kind)} '{entry.Code}' links to missing {KindCode(kind)} '{code}'.");
            }
        }

        return errors;
    }

    private static Dictionary<string, string> IndexGuidePages(
        IEnumerable<KeyValuePair<string, string>> pages,
        string locale)
    {
        var indexed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawCode, markdown) in pages)
        {
            var code = ManifestResourceLookup.NormalizeName(rawCode);
            if (string.IsNullOrWhiteSpace(code) || !indexed.TryAdd(code, markdown))
                throw new InvalidDataException($"Guide code '{code}' is empty or duplicated in locale '{locale}'.");
        }

        return indexed;
    }

    private static KeyValuePair<string, string>[] ReadGuidePages(string locale)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var prefix = $"help/{locale}/guide/";
        return assembly.GetManifestResourceNames()
            .Select(name => (Name: name, LogicalName: ManifestResourceLookup.NormalizeName(name)))
            .Where(resource => resource.LogicalName.StartsWith(prefix, StringComparison.Ordinal)
                && resource.LogicalName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .OrderBy(resource => resource.LogicalName, StringComparer.Ordinal)
            .Select(resource => new KeyValuePair<string, string>(
                resource.LogicalName[prefix.Length..^3],
                ReadResource(assembly, resource.Name)))
            .ToArray();
    }

    private static KeyValuePair<string, string>[] WithGeneratedShortcutPage(string locale, CultureInfo? culture = null)
    {
        var pages = ReadGuidePages(locale).ToDictionary(page => page.Key, page => page.Value, StringComparer.Ordinal);
        pages["keyboard-shortcuts"] = KeyboardShortcutCatalog.RenderHelpPage(culture ?? CultureInfo.GetCultureInfo(locale));
        return pages.OrderBy(page => page.Key, StringComparer.Ordinal).ToArray();
    }

    private static GuideMetadata ReadGuideMetadata(string markdown)
    {
        var lines = markdown.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var titleIndex = Array.FindIndex(lines, line => line.StartsWith("# ", StringComparison.Ordinal));
        var title = titleIndex < 0 ? null : lines[titleIndex][2..].Trim();
        var paragraphIndex = titleIndex < 0 ? 0 : titleIndex + 1;
        while (paragraphIndex < lines.Length
            && (string.IsNullOrWhiteSpace(lines[paragraphIndex])
                || lines[paragraphIndex].StartsWith('#')))
            paragraphIndex++;

        var paragraph = lines.Skip(paragraphIndex).TakeWhile(line => !string.IsNullOrWhiteSpace(line));
        var description = string.Join(" ", paragraph).Trim();
        description = MarkdownInlineLinkPattern.Replace(description, "${text}");
        description = MarkdownMarksPattern.Replace(description, string.Empty);
        return new GuideMetadata(
            string.IsNullOrWhiteSpace(title) ? null : title,
            string.IsNullOrWhiteSpace(description) ? null : description);
    }

    // A translation supplies the Subjects it has; English fills the rest, as it does for every other field.
    private static IReadOnlyList<SubjectHelp> ReadSubjects(string locale)
    {
        var merged = new SortedDictionary<string, SubjectHelp>(StringComparer.Ordinal);
        foreach (var name in locale == EnglishLocale ? new[] { EnglishLocale } : new[] { EnglishLocale, locale })
        {
            if (ReadResource($"help/{name}/subjects.json") is not { } resource)
                continue;
            using var document = JsonDocument.Parse(resource);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var subjectId = property.Name;
                merged[property.Name] = new SubjectHelp(
                    property.Name,
                    property.Value.GetProperty("title").GetString()!,
                    property.Value.GetProperty("description").GetString()!,
                    () => ReadResource($"help/{locale}/subjects/{subjectId}.md")
                        ?? ReadResource($"help/{EnglishLocale}/subjects/{subjectId}.md"),
                    property.Value.TryGetProperty("terms", out var terms)
                        ? terms.EnumerateArray().Select(term => term.GetString()!).ToArray()
                        : merged.GetValueOrDefault(property.Name)?.Terms);
            }
        }

        return merged.Values.ToArray();
    }

    private static IReadOnlyDictionary<string, string> ReadRefusalWhy(string locale)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in locale == EnglishLocale ? new[] { EnglishLocale } : new[] { EnglishLocale, locale })
        {
            if (ReadResource($"help/{name}/refusals.json") is not { } resource)
                continue;
            using var document = JsonDocument.Parse(resource);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Value.TryGetProperty("why", out var why) && why.GetString() is { } text)
                    merged[property.Name] = text;
        }

        return merged;
    }

    /// <summary>Title-only projection for callers that also generate Guide pages.</summary>
    /// <param name="culture">The requested resource culture, including its regional fallback chain.</param>
    internal static IReadOnlyDictionary<string, string> ReadUiTitles(CultureInfo culture)
    {
        var locale = culture.TwoLetterISOLanguageName;
        if (string.IsNullOrWhiteSpace(locale) || locale == "iv") locale = EnglishLocale;
        var english = ReadMetadata(EnglishLocale, HelpEntryKind.Ui);
        var localized = locale == EnglishLocale ? new Dictionary<string, Metadata>() : ReadMetadata(locale, HelpEntryKind.Ui);
        return english.Keys.Concat(localized.Keys).Distinct(StringComparer.Ordinal).ToDictionary(code => code,
            code => UiTitle(english.GetValueOrDefault(code), localized.GetValueOrDefault(code), culture)
                ?? throw new InvalidDataException($"Help UI title for '{code}' is missing."), StringComparer.Ordinal);
    }

    private static string? UiTitle(Metadata? english, Metadata? localized, CultureInfo culture)
    {
        var resourceId = english?.TitleResource ?? localized?.TitleResource;
        return resourceId is null
            ? localized?.Title ?? english?.Title
            : InterfaceTitles.GetString(resourceId, culture)
                ?? throw new InvalidDataException($"Window title resource '{resourceId}' is missing.");
    }

    private static Dictionary<string, Metadata> ReadMetadata(string locale, HelpEntryKind kind)
    {
        var resource = ReadResource($"help/{locale}/{KindPlural(kind)}.json");
        if (resource is null)
            return new Dictionary<string, Metadata>(StringComparer.Ordinal);

        using var document = JsonDocument.Parse(resource);
        var result = new Dictionary<string, Metadata>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var value = property.Value;
            result.Add(property.Name, new Metadata(
                value.TryGetProperty("title", out var title) ? title.GetString() : null,
                value.GetProperty("description").GetString(),
                value.GetProperty("source").GetString(),
                value.TryGetProperty("fields", out var fields)
                    ? fields.EnumerateObject().ToDictionary(
                        field => field.Name, field => field.Value.GetString()!, StringComparer.Ordinal)
                    : null,
                value.TryGetProperty("goals", out var goals)
                    ? goals.EnumerateArray().Select(goal => goal.GetString()!).ToArray()
                    : null,
                value.TryGetProperty("guides", out var guides)
                    ? guides.EnumerateArray().Select(guide => guide.GetString()!).ToArray()
                    : null,
                value.TryGetProperty("redirect", out var redirect) ? redirect.GetString() : null,
                value.TryGetProperty("titleResource", out var titleResource) ? titleResource.GetString() : null));
        }

        return result;
    }

    private static string? ReadPage(string locale, HelpEntryKind kind, string code) =>
        ReadResource($"help/{locale}/{KindFolder(kind)}/{CreateSlug(code)}.md");

    /// <summary>The names of the shipped example files, each the file name without its extension, such as <c>tamil-words</c>.</summary>
    public static IReadOnlyList<string> ExampleNames() =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Select(ManifestResourceLookup.NormalizeName)
            .Where(name => name.StartsWith("help/en/examples/", StringComparison.Ordinal))
            .Select(name => Path.GetFileNameWithoutExtension(name))
            .Order(StringComparer.Ordinal).ToArray();

    /// <summary>The full text of a shipped example file by name, or null when none has that name.</summary>
    public static string? ReadExample(string name)
    {
        var file = Assembly.GetExecutingAssembly().GetManifestResourceNames().Select(ManifestResourceLookup.NormalizeName)
            .FirstOrDefault(resource => resource.StartsWith("help/en/examples/", StringComparison.Ordinal) &&
                                        string.Equals(Path.GetFileNameWithoutExtension(resource), name, StringComparison.Ordinal));
        return file is null ? null : ReadResource(file);
    }

    private static string? ReadResource(string logicalName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = ManifestResourceLookup.FindPhysicalName(
            assembly.GetManifestResourceNames(), logicalName);
        return resourceName is null ? null : ReadResource(assembly, resourceName);
    }

    private static string ReadResource(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"The embedded Help resource '{resourceName}' could not be opened.");
        using var reader = new StreamReader(stream);
        return NormalizeLineEndings(reader.ReadToEnd());
    }

    internal static string NormalizeLineEndings(string text) => ManifestResourceLookup.NormalizeLineEndings(text);

    /// <summary>Builds a locale-prefixed documentation route for a Help entry.</summary>
    /// <param name="locale">The two-letter locale code.</param>
    /// <param name="kind">The entry category.</param>
    /// <param name="slug">The entry slug, including its Guide hierarchy when applicable.</param>
    internal static string BuildUrl(string locale, HelpEntryKind kind, string slug)
    {
        var prefix = SiteRoot + LocalePrefix(locale);
        if (kind == HelpEntryKind.Guide)
        {
            if (slug == "learn/index")
                return prefix + "/learn/";
            if (slug.StartsWith("learn/", StringComparison.Ordinal))
                return prefix + "/learn/" + slug["learn/".Length..] + "/";
            return prefix + "/guide/" + slug + "/";
        }

        var section = kind switch
        {
            HelpEntryKind.Command => "commands",
            HelpEntryKind.Ui => "controls",
            HelpEntryKind.Term => "terms",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return prefix + "/reference/" + section + "/" + slug + "/";
    }

    private static string LocalePrefix(string locale) => locale == EnglishLocale ? string.Empty : "/" + locale;

    private static string KindPlural(HelpEntryKind kind) => kind switch
    {
        HelpEntryKind.Command => "commands",
        HelpEntryKind.Ui => "ui",
        HelpEntryKind.Term => "terms",
        HelpEntryKind.Guide => "guide",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string KindFolder(HelpEntryKind kind) => kind switch
    {
        HelpEntryKind.Command => "commands",
        HelpEntryKind.Ui => "ui",
        HelpEntryKind.Term => "terms",
        HelpEntryKind.Guide => "guide",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string KindCode(HelpEntryKind kind) => kind switch
    {
        HelpEntryKind.Command => "command",
        HelpEntryKind.Ui => "ui",
        HelpEntryKind.Term => "term",
        HelpEntryKind.Guide => "guide",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static HelpEntryKind ParseKind(string code) => code switch
    {
        "cmd" => HelpEntryKind.Command,
        "ui" => HelpEntryKind.Ui,
        "term" => HelpEntryKind.Term,
        "guide" => HelpEntryKind.Guide,
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    private static string CreateSlug(string code)
    {
        var slug = Regex.Replace(code.ToLowerInvariant(), @"[^a-z0-9]+", "-");
        return slug.Trim('-');
    }

    private sealed record Metadata(
        string? Title, string? Description, string? Source, Dictionary<string, string>? Fields = null,
        string[]? Goals = null, string[]? Guides = null, string? Redirect = null, string? TitleResource = null);

    // A translation supplies the fields it has; English fills the rest, as it does for every other field.
    private static IReadOnlyDictionary<string, string>? MergeFields(
        Dictionary<string, string>? english, Dictionary<string, string>? localized)
    {
        if (english is null && localized is null)
            return null;
        var merged = new Dictionary<string, string>(english ?? new(), StringComparer.Ordinal);
        foreach (var (name, text) in localized ?? new())
            merged[name] = text;
        return merged;
    }

    private sealed record GuideMetadata(string? Title, string? Description);
}
