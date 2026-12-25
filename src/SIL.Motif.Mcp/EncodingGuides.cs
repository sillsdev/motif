using ModelContextProtocol.Protocol;
using SIL.Motif.Help;

namespace SIL.Motif.Mcp;

internal static class EncodingGuides
{
    internal const string UriPrefix = "motif://guides/";
    // The guides live once, in the Help content, so `motif help` and motif_guide serve the same text.
    private const string HelpGuideCodePrefix = "encoding/";
    internal const string ParsimonyRecipeUriPrefix = "motif://parsimony/recipes/";

    private static readonly Guide[] Guides =
    [
        new("suffix-prefix-slots", "Prefix and suffix slots",
            "Encode affixes in ordered template slots and check required positions.",
            "suffix-prefix-slots.md"),
        new("conditioned-allomorphs", "Phonologically conditioned allomorphs",
            "Encode conditioned forms under one morpheme when the evidence supports it.",
            "conditioned-allomorphs.md"),
        new("feature-conditioned-slots", "Feature-conditioned template slots",
            "Use grammatical feature values to restrict which affix fills a slot.",
            "feature-conditioned-slots.md"),
        new("nasal-assimilation", "Segmental nasal assimilation",
            "Encode a supported nasal sound change as a phonological rule.",
            "nasal-assimilation.md"),
        new("phonological-rules", "Authoring and editing phonological rules",
            "Encode a regular rewrite rule with one or more ordered right-hand sides, contexts and rule features.",
            "phonological-rules.md"),
        new("feature-rules", "Feature changes and alpha variables",
            "Change named features on a matched segment and express alpha agreement or disagreement.",
            "feature-rules.md"),
        new("archiphonemes", "Archiphonemes and the glottal stop",
            "Encode a sound only the underlying form carries as an ordinary phoneme, and a glottal stop.",
            "archiphonemes.md"),
        new("no-inflection", "A supported finding of no inflection",
            "Avoid inventing affixes when comparable forms show no inflection.",
            "no-inflection.md"),
        new("mechanism-ladder", "The mechanism ladder",
            "Choose the tightest FieldWorks mechanism that fixes a wrong parse, with Black's lines for each rung.",
            "mechanism-ladder.md"),
        new("stem-names", "Stem names",
            "Choose a stem form by the word's inflection features: Black's account and the Motif verbs, in order.",
            "stem-names.md"),
        new("workflow", "Work through one grammar question",
            "Inspect the project, make a small Proposal, run a Trial and hand off the evidence.",
            "workflow.md"),
        new("ask-the-linguist", "Ask the linguist when evidence runs out",
            "Choose when to guess, ask one evidence-backed question or defer.",
            "ask-the-linguist.md"),
        new("parsimony-references", "Parsimony references",
            "Resolve the citation keys used by Parsimony measures to their full source citations.",
            null),
    ];

    internal static IReadOnlyList<string> Topics { get; } = Guides.Select(guide => guide.Topic).ToArray();

    internal static IReadOnlyList<Resource> Resources { get; } = Guides.Select(guide => new Resource
        {
            Uri = UriPrefix + guide.Topic,
            Name = guide.Topic,
            Title = guide.Title,
            Description = guide.Description,
            MimeType = "text/markdown",
        })
        .Concat(ParsimonyRecipeCatalog.Load().Recipes.Select(recipe => new Resource
        {
            Uri = ParsimonyRecipeUriPrefix + recipe.MeasureId,
            Name = recipe.MeasureId,
            Title = recipe.Title,
            Description = $"Parsimony recipe for measure {recipe.MeasureId}.",
            MimeType = "text/markdown",
        }))
        .ToArray();

    internal static ListResourcesResult ListResources() => new() { Resources = Resources.ToList() };

    internal static ReadResourceResult ReadResource(string uri)
    {
        if (uri.StartsWith(ParsimonyRecipeUriPrefix, StringComparison.Ordinal))
        {
            var measureId = uri[ParsimonyRecipeUriPrefix.Length..];
            var recipe = ParsimonyRecipeCatalog.Load().Find(measureId)
                ?? throw new InvalidOperationException($"There is no recipe resource at '{uri}'.");
            return new ReadResourceResult
            {
                Contents =
                [
                    new TextResourceContents
                    {
                        Uri = uri,
                        MimeType = "text/markdown",
                        Text = recipe.Page,
                    },
                ],
            };
        }

        var guide = Guides.SingleOrDefault(candidate => UriPrefix + candidate.Topic == uri)
            ?? throw new InvalidOperationException($"There is no guide resource at '{uri}'.");
        return new ReadResourceResult
        {
            Contents =
            [
                new TextResourceContents
                {
                    Uri = uri,
                    MimeType = "text/markdown",
                    Text = ReadText(guide),
                },
            ],
        };
    }

    internal static string ReadTopic(string topic)
    {
        var guide = Guides.SingleOrDefault(candidate => candidate.Topic == topic)
            ?? throw new ArgumentOutOfRangeException(nameof(topic), topic, "Choose one of the listed guide topics.");
        return ReadText(guide);
    }

    private static string ReadText(Guide guide)
    {
        if (guide.FileName is null) return ParsimonyReferenceCatalog.Load().ToMarkdown();
        var page = HelpCatalog.Load().Find(HelpEntryKind.Guide, HelpGuideCodePrefix + guide.FileName[..^3])?.HelpPage
            ?? throw new InvalidOperationException($"The shared Help guide for '{guide.Topic}' is missing.");
        return ManifestResourceLookup.NormalizeLineEndings(page);
    }

    private sealed record Guide(string Topic, string Title, string Description, string? FileName);
}
