using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using SIL.Motif.Cli;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Help;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class HelpCatalogTests
{
    [Fact]
    public void GdrShowHelpExplainsTheMarkdownFormat()
    {
        var entry = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"))
            .Find(HelpEntryKind.Command, "guide show")!;
        Assert.Contains("format fw-md", entry.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("--format", entry.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("--json", entry.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("Advanced AI", entry.Description, StringComparison.Ordinal);
        Assert.Contains("--json", entry.HelpPage!, StringComparison.Ordinal);
        Assert.Contains("--format fw-md", CommandCatalog.Find("guide show")!.Cli!.UsageLines.Single());
    }

    [Fact]
    public void NoHelpEntryOrUsageLineSaysGdrForAGuideSection()
    {
        var avoided = new Regex(@"GDR-n|GDR number|<GDR", RegexOptions.CultureInvariant);
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        foreach (var entry in catalog.Entries)
        {
            Assert.False(avoided.IsMatch(entry.Description ?? ""), entry.Code + " description");
            Assert.False(avoided.IsMatch(entry.HelpPage ?? ""), entry.Code + " page");
        }

        foreach (var command in CommandCatalog.CliCommands)
            foreach (var line in command.Cli!.UsageLines) Assert.False(avoided.IsMatch(line), line);
    }

    [Fact]
    public void HelpTextNormalizesWindowsLineEndings()
    {
        Assert.Equal("# Title\n\nText\nMore", HelpCatalog.NormalizeLineEndings("# Title\r\n\r\nText\rMore"));
    }

    [Fact]
    public void NoHelpPageSaysASegmentListOutputProducesAnyMember()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var pages = catalog.Entries.Where(entry => entry.HelpPage is not null).ToArray();

        Assert.DoesNotContain(pages, entry => entry.HelpPage!.Contains("produces any member", StringComparison.Ordinal));
        Assert.DoesNotContain(pages, entry => entry.HelpPage!.Contains("both members can surface", StringComparison.Ordinal));
        Assert.DoesNotContain(pages, entry => entry.HelpPage!.Contains("yields only r", StringComparison.Ordinal));
        Assert.DoesNotContain(pages, entry => entry.HelpPage!.Contains("give only *r*", StringComparison.Ordinal));
        var learn = Assert.Single(pages, entry => entry.Code == "learn/phonological-rules").HelpPage!;
        Assert.Contains("alternate form", learn, StringComparison.Ordinal);
        Assert.Contains("applies only the features the members share", learn, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyAllPendingHelpSynopsisMatchesTheCommandCatalog()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var help = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, "apply --all-pending"));
        var example = Assert.Single(Assert.IsType<string>(help.HelpPage).Split('\n'),
            line => line.StartsWith("motif apply --all-pending", StringComparison.Ordinal));
        var usage = Assert.Single(CommandCatalog.Find("apply --all-pending")!.Cli!.UsageLines);

        Assert.Equal("motif " + usage.Replace("<fwdata>", "<project>", StringComparison.Ordinal), example);
    }

    [Fact]
    public void EveryGuideTopicNamedByACommandIsAnEncodingGuide()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var named = catalog.Entries.Where(entry => entry.Kind == HelpEntryKind.Command && entry.Guides is not null).ToArray();

        Assert.NotEmpty(named);
        foreach (var entry in named)
        {
            Assert.InRange(entry.Guides!.Count, 1, 3);
            foreach (var topic in entry.Guides)
                Assert.NotNull(catalog.Find(HelpEntryKind.Guide, "encoding/" + topic));
        }
    }

    // A redirect ends "(guide a, b)"; each name must be a topic motif_guide and motif help serve.
    [Fact]
    public void EveryGuideNamedInARedirectResolves()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var pointers = catalog.Entries.Where(entry => entry.Redirect is not null)
            .SelectMany(entry => Regex.Matches(entry.Redirect!, @"\(guide ([a-z\-, ]+)\)")
                .Select(match => (entry.Code, Topics: match.Groups[1].Value.Split(", "))))
            .ToArray();

        Assert.NotEmpty(pointers);
        foreach (var (code, topics) in pointers)
            foreach (var topic in topics)
                Assert.True(catalog.Find(HelpEntryKind.Guide, "encoding/" + topic) is not null,
                    $"'{code}' points at guide '{topic}', which does not exist.");
    }

    [Theory]
    [InlineData("compose-author-stem-name", "stem-names")]
    [InlineData("compose-edit-stem-allomorph-stem-name", "stem-names")]
    [InlineData("compose-author-exception-feature", "mechanism-ladder")]
    [InlineData("compose-edit-exception-features", "mechanism-ladder")]
    public void StemNameAndExceptionFeatureComposersPointAtTheirGuide(string verb, string topic)
    {
        var entry = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"))
            .Find(HelpEntryKind.Command, verb)!;

        Assert.Contains(topic, entry.Guides!);
        Assert.Contains(topic, entry.Redirect!, StringComparison.Ordinal);
        Assert.Contains(topic, entry.McpGuideLine!, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryCommandWithGuidesAlsoHasAShortRedirectLine()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        foreach (var entry in catalog.Entries.Where(entry => entry.Kind == HelpEntryKind.Command && entry.Guides is not null))
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Redirect), $"'{entry.Code}' has guides but no redirect.");
            Assert.InRange(entry.Redirect!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length, 8, 45);
        }
    }

    [Fact]
    public void TheMissingPathRefusalCoversBothAddingAndReading()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var why = catalog.RefusalWhy("source.path-missing")!;

        Assert.Contains("--path", why);
        Assert.Contains("compose-set-source-path", why);
        Assert.Contains("compose-set-source-status", why);
    }

    // MCP descriptions and motif help both show the redirect, so it is where an agent learns when not to compose.
    [Fact]
    public void EveryComposingCommandSaysWhenToUseItAndWhatToUseOtherwise()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var composing = catalog.Entries.Where(entry => entry.Kind == HelpEntryKind.Command &&
            (entry.Code == "compose" || entry.Code.StartsWith("compose-", StringComparison.Ordinal))).ToArray();

        Assert.Contains(composing, entry => entry.Code == "compose-batch");
        foreach (var entry in composing)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Redirect), $"'{entry.Code}' does not say when to use it.");
            Assert.Matches(new Regex("^Use only (if|when) [^;]+; otherwise "), entry.Redirect!);
            Assert.InRange(Regex.Matches(entry.Redirect!, @"[.!?](?:\s|$)").Count, 1, 3);
            Assert.InRange(entry.Redirect!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length, 8, 45);
            foreach (Match named in Regex.Matches(entry.Redirect!, @"\bcompose-[a-z-]*[a-z]"))
                Assert.NotNull(catalog.Find(HelpEntryKind.Command, named.Value));
        }
    }

    // Composers that change no grammar rule or lexical form, so no phenomenon guide applies.
    private static readonly IReadOnlyDictionary<string, string> ComposersWithoutGuides = new Dictionary<string, string>
    {
        ["compose-edit-definition"] = "authors a sense meaning without encoding a grammar phenomenon",
        ["compose-edit-gloss"] = "authors a short translation equivalent without encoding a grammar phenomenon",
        ["compose-edit-lexical-note"] = "authors lexical documentation without encoding a grammar phenomenon",
        ["compose-author-text"] = "adds a text to analyse, not grammar",
        ["compose-author-wordform"] = "adds one corpus wordform, not grammar",
        ["compose-edit-text-notes"] = "replaces the Notes of existing text segments, not grammar",
        ["compose-delete-empty-sense"] = "removes an empty sense, which encodes no phenomenon",
        ["compose-edit-clitic-attachment"] = "restricts the categories a clitic attaches to, a lexical property of one analysis",
        ["compose-edit-morph-type"] = "changes an existing stem form within its morph-type family",
        ["compose-delete-lexical-entry"] = "removes a whole unreferenced entry, a lexical clean-up rather than a grammar rule",
        ["compose-delete-sense"] = "removes a sense kept elsewhere, a lexical clean-up rather than a grammar rule",
        ["compose-remove-alternate-form"] = "removes an unused alternate form, a lexical clean-up rather than a grammar rule",
        ["compose-retire-boundary-marker"] = "removes a stray duplicate boundary marker, a sound-inventory clean-up rather than a grammar rule",
        ["compose-merge-boundary-markers"] = "re-points a duplicate boundary marker's uses and removes it, a sound-inventory clean-up rather than a grammar rule",
        ["compose-set-phonological-rule-disabled"] = "switches an existing rule off or on, a state change rather than a new encoding",
        ["compose-delete-phonological-rule"] = "removes an existing rule, a clean-up rather than a new encoding",
        ["compose-delete-exception-feature"] = "removes an unused exception feature, a clean-up rather than a grammar rule",
        ["compose-delete-phonological-feature"] = "removes an unused closed phonological feature, a clean-up rather than a grammar rule",
        ["compose-delete-inflection-feature"] = "removes an unused closed inflection feature, a clean-up rather than a grammar rule",
        ["compose-delete-inflection-feature-value"] = "removes an unused value of a closed inflection feature, a clean-up rather than a grammar rule",
        ["compose-delete-environment"] = "removes an unused environment, a sound-inventory clean-up rather than a grammar rule",
        ["compose-detach-environment"] = "takes an environment off its allomorphs, a sound-inventory clean-up rather than a grammar rule",
        ["compose-delete-inflection-class"] = "removes an unused inflection class, a clean-up rather than a grammar rule",
        ["compose-delete-natural-class"] = "removes an unused natural class, a sound-inventory clean-up rather than a grammar rule",
        ["compose-delete-text-segment-note"] = "removes a Note of a text segment, a text clean-up rather than a grammar rule",
        ["compose-delete-text"] = "removes a Text, corpus content rather than a grammar rule",
        ["compose-set-text-name"] = "renames a Text's title or abbreviation, metadata rather than a grammar rule",
        ["compose-edit-lexical-relation"] = "links entries or senses with a lexical relation such as synonym or antonym, lexicon metadata rather than a grammar rule",
        ["compose-move-example"] = "moves an example sentence to another sense, a lexical clean-up rather than a grammar rule",
        ["compose-edit-inflection-class-parent"] = "moves an existing inflection class under another, a class-hierarchy restructuring rather than a new grammar rule",
        ["compose-edit-part-of-speech-parent"] = "moves an existing part of speech under another, a category-tree restructuring rather than a new grammar rule",
        ["compose-set-stem-part-of-speech-by-query"] = "retags the category of existing stems by query, a lexical clean-up rather than a grammar rule",
        ["compose-add-example"] = "adds an example sentence to a sense, a lexical addition rather than a grammar rule",
        ["compose-add-sense"] = "adds a sense to an existing entry, a lexical addition rather than a grammar rule",
        ["compose-reorder-senses"] = "reorders an entry's existing top-level senses for display, not a grammar rule",
        ["compose-author-variant-type"] = "defines an irregularly inflected variant type in the Variant Entry Types list",
        ["compose-edit-variant-type"] = "edits an irregularly inflected variant type in the Variant Entry Types list",
        ["compose-set-sense-msa"] = "points a sense at another analysis of its entry, a lexical restructuring rather than a grammar rule",
        ["compose-move-sense-to-entry"] = "moves a sense into an entry of its own, a lexical restructuring rather than a grammar rule",
        ["compose-link-variant"] = "links existing entries and senses rather than encoding a grammar rule",
        ["compose-unlink-variant"] = "unlinks or removes an existing variant reference rather than encoding a grammar rule",
        ["compose-make-variant-of"] = "links existing entries rather than encoding a grammar rule",
        ["compose-make-variants-of"] = "links many existing entries rather than encoding a grammar rule",
        ["compose-strip-variant-senses"] = "repairs existing variant entries rather than encoding a grammar rule",
        ["compose-author-variant-entry"] = "creates a variant entry rather than encoding a grammar rule",
        ["compose-merge-lexical-entries"] = "merges two entries into one, a lexical clean-up rather than a grammar rule",
        ["compose-merge-senses"] = "merges two duplicate senses into one, a lexical clean-up rather than a grammar rule",
        ["compose-record-source-validated-decision"] = "records a decision a program made from cited sources, not a grammar rule",
        ["compose-add-source"] = "edits the project's Motif Sources list, not a grammar rule",
        ["compose-set-source-name"] = "edits the project's Motif Sources list, not a grammar rule",
        ["compose-set-source-context"] = "edits the project's Motif Sources list, not a grammar rule",
        ["compose-set-source-versification"] = "edits the project's Motif Sources list, not a grammar rule",
        ["compose-set-source-path"] = "edits the project's Motif Sources list, not a grammar rule",
        ["compose-set-source-status"] = "edits the project's Motif Sources list, not a grammar rule",
        ["compose-set-occurrence-approval"] = "approves a word of a Source with an analysis, not a grammar rule",
    };

    [Fact]
    public void EveryGrammarComposerNamesAnEncodingGuideUnlessAllowListed()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var composers = SIL.Motif.Commands.ProposalCommands.ComposerDescriptors.Select(composer => composer.Verb)
            .Concat(["compose", "compose-batch", "new", "order-allomorphs", "retire-allomorph", "retire-redundant-zero-affix"])
            .Distinct().Select(verb => catalog.Find(HelpEntryKind.Command, verb) ?? throw new InvalidOperationException(verb)).ToArray();

        Assert.Contains(composers, entry => entry.Code == "compose-author-affix-process");
        foreach (var entry in composers)
        {
            if (ComposersWithoutGuides.ContainsKey(entry.Code))
                Assert.Null(entry.Guides);
            else
                Assert.True(entry.Guides is { Count: > 0 }, $"'{entry.Code}' names no encoding guide.");
        }
    }

    [Fact]
    public void EveryTypedComposerFieldHasAHelpDescriptionAndNoDescriptionIsOrphaned()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        foreach (var composer in SIL.Motif.Commands.ProposalCommands.ComposerDescriptors)
        {
            var entry = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, composer.Verb));
            var described = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(entry.Fields);
            var expected = composer.FieldNames.Append("draft").Order(StringComparer.Ordinal);
            var topLevel = described.Keys.Where(key => !key.Contains('.', StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            Assert.Equal(expected, topLevel);
            var nested = NestedSchemaPaths(composer.Schema());
            foreach (var key in described.Keys.Where(key => key.Contains('.', StringComparison.Ordinal)))
                Assert.True(nested.Contains(key), $"'{composer.Verb}' has orphaned Help field '{key}'.");
            Assert.All(described, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key));
        }
    }

    private static HashSet<string> NestedSchemaPaths(System.Text.Json.Nodes.JsonObject schema, string prefix = "")
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (schema["properties"] is not System.Text.Json.Nodes.JsonObject properties) return paths;
        foreach (var (name, node) in properties)
        {
            var path = prefix.Length == 0 ? name : $"{prefix}.{name}";
            if (prefix.Length > 0) paths.Add(path);
            if (node is System.Text.Json.Nodes.JsonObject property)
            {
                if (property["properties"] is System.Text.Json.Nodes.JsonObject)
                    paths.UnionWith(NestedSchemaPaths(property, path));
                else if (property["items"] is System.Text.Json.Nodes.JsonObject items)
                {
                    if (items["properties"] is System.Text.Json.Nodes.JsonObject)
                        paths.UnionWith(NestedSchemaPaths(items, path));
                    else if (items["items"] is System.Text.Json.Nodes.JsonObject inner &&
                             inner["properties"] is System.Text.Json.Nodes.JsonObject)
                    {
                        paths.Add($"{path}.items");
                        paths.UnionWith(NestedSchemaPaths(inner, path));
                    }
                    else if (items["oneOf"] is System.Text.Json.Nodes.JsonArray oneOf)
                    {
                        foreach (var branch in oneOf.OfType<System.Text.Json.Nodes.JsonObject>())
                        {
                            if (branch["properties"] is System.Text.Json.Nodes.JsonObject)
                                paths.UnionWith(NestedSchemaPaths(branch, path));
                            else if (branch["type"]?.GetValue<string>() == "array")
                                paths.Add($"{path}.items");
                        }
                    }
                    else if (items["type"]?.GetValue<string>() == "string")
                        paths.Add($"{path}.items");
                }
            }
        }
        return paths;
    }

    [Fact]
    public void ATypedComposerVerbAppearsOnceInTheCatalogWithTheSharedUsage()
    {
        foreach (var composer in SIL.Motif.Commands.ProposalCommands.ComposerDescriptors)
        {
            if (composer.CliRoute is { } route)
            {
                // One CLI route: the composer has no verb of its own and its Help shows the route's usage.
                Assert.Null(CommandCatalog.Find(composer.Verb)?.Cli);
                Assert.NotNull(CommandCatalog.Find(route)?.Cli);
                continue;
            }
            var command = Assert.Single(CommandCatalog.CliCommands, descriptor => descriptor.Name == composer.Verb);
            var expected = composer.CliUsage is { } custom
                ? custom
                : composer.Verb + " --draft <name> --project <fwdata> --intent '<closed intent JSON>'";
            Assert.StartsWith(expected, Assert.Single(command.Cli!.UsageLines), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EnglishCatalogCoversEveryReleasedCommandAndRequiredTerms()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var commands = catalog.Entries.Where(entry => entry.Kind == HelpEntryKind.Command &&
            CommandCatalog.All.Any(command => command.Surface == CommandSurface.Released &&
                command.Name == entry.Code)).ToList();

        Assert.Equal("en", catalog.Locale);
        Assert.Equal(
            CommandCatalog.All.Where(command => command.Surface == CommandSurface.Released)
                .Select(command => command.Name).Order(StringComparer.Ordinal),
            commands.Select(entry => entry.Code).Order(StringComparer.Ordinal));
        Assert.All(commands, entry =>
        {
            Assert.InRange(entry.Title.Length, 1, 30);
            Assert.False(string.IsNullOrWhiteSpace(entry.Description));
            var sentenceCount = Regex.Matches(entry.Description, @"[.!?](?:\s|$)").Count;
            Assert.InRange(sentenceCount, 1, 3);
            Assert.NotEqual(Normalize(entry.Title), Normalize(entry.Description));
            Assert.False(string.IsNullOrWhiteSpace(entry.HelpPage));
        });
        Assert.All(new[]
        {
            "proposal", "trial", "dry-run", "assessment", "baseline", "preflight", "drift",
            "default-selection", "overview", "text-coverage",
        }, code => Assert.NotNull(catalog.Find(HelpEntryKind.Term, code)));
        Assert.Empty(catalog.ValidateLinks());
    }

    [Fact]
    public void HelpLinksResolveAgainstTheHelpExport()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var exportedEntries = catalog.Entries.Where(entry => entry.Kind != HelpEntryKind.Command ||
            CommandCatalog.All.Any(command => command.Name == entry.Code &&
                command.Surface is CommandSurface.Released)).ToArray();
        var subjectPages = catalog.Subjects.Where(subject => subject.HelpPage is not null)
            .Select(subject => new HelpEntry(HelpEntryKind.Guide, "subject/" + subject.Id, subject.Id,
                subject.Title, subject.Description, "Subject Markdown", subject.HelpPage, ""));

        Assert.NotNull(catalog.Find(HelpEntryKind.Command, "lexicon-import"));
        Assert.DoesNotContain(exportedEntries,
            entry => entry.Kind == HelpEntryKind.Command && entry.Code == "lexicon-import");
        Assert.Empty(HelpCatalog.ValidateLinks(exportedEntries.Concat(subjectPages)));
    }

    [Fact]
    public void ParsimonyCommandsHaveCompleteHelpEntries()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        foreach (var code in new[]
                 {
                     "parsimony", "parsimony --wait", "parsimony record-types",
                     "parsimony dispose", "parsimony revise", "parsimony retract",
                     "retire-allomorph",
                     "retire-redundant-zero-affix",
                     "compose-author-phonological-rule",
                     "compose-author-affix-slot",
                     "compose-author-affix-template",
                     "compose-author-lexical-entry",
                     "compose-author-circumfix",
                     "compose-add-morphosyntax-analysis",
                     "compose-author-alternate-form",
                     "compose-edit-allomorph-condition",
                     "compose-edit-part-of-speech-inflection-class-default",
                     "compose-edit-affix-inflection-classes",
                     "compose-edit-stem-allomorph-stem-name",
                     "compose-edit-stem-inflection-class",
                     "compose-edit-compound-rule",
                     "compose-set-no-default-compounding",
                     "compose-set-max-roots",
                     "compose-set-del-reapps",
                     "compose-set-catalog-source-id",
                     "compose-set-text-occurrence-analysis",
                     "compose-set-morph-bundle-sense",
                     "compose-set-active-parser",
                     "compose-set-affix-max-apps",
                     "compose-set-not-on-clitics",
                     "compose-set-character-class",
                     "compose-set-homograph-ws",
                     "compose-rewrite-lexeme-form",
                     "order-allomorphs",
                     "compose-author-text",
                     "compose-author-wordform",
                     "compose-edit-analysis-decision",
                     "compose-batch",
                 })
        {
            var entry = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, code));
            Assert.InRange(entry.Title.Length, 1, 30);
            Assert.False(string.IsNullOrWhiteSpace(entry.Description));
            Assert.False(string.IsNullOrWhiteSpace(entry.HelpPage));
        }
    }

    [Fact]
    public void DraftWorkflowAndApplyHelpCoversPromotedCommandsAndReadinessBoundaries()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        foreach (var code in new[] { "label", "proposal rationale", "proposal comment add", "proposal comment edit", "proposal comment delete", "apply --proposal" })
        {
            var entry = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, code));
            Assert.InRange(entry.Title.Length, 1, 30);
            Assert.False(string.IsNullOrWhiteSpace(entry.Description));
            Assert.False(string.IsNullOrWhiteSpace(entry.HelpPage));
        }

        var releasedApply = catalog.GetHelpPage(HelpEntryKind.Command, "apply --proposal")!;
        Assert.Contains("apply.not-ready", releasedApply, StringComparison.Ordinal);
        Assert.Contains("no stems", releasedApply, StringComparison.Ordinal);
        Assert.Contains("`--force` skips the Readiness reasons", releasedApply, StringComparison.Ordinal);
        Assert.Contains("does not bypass checks", releasedApply, StringComparison.Ordinal);
        Assert.Null(catalog.Find(HelpEntryKind.Command, "apply"));
    }

    [Fact]
    public void DraftCreationBatchAndFinalizeHelpRequireBothReviewFields()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        foreach (var code in new[] { "new", "compose-batch", "finalize" })
        {
            var entry = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, code));
            Assert.Contains("label", entry.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Rationale", entry.Description, StringComparison.OrdinalIgnoreCase);
            var page = catalog.GetHelpPage(HelpEntryKind.Command, code)!;
            Assert.Contains("label", page, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Rationale", page, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AffixAuthoringHelpDescribesConditionsOnEachForm()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var entry = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, "compose-author-lexical-entry"));
        var entryPage = catalog.GetHelpPage(HelpEntryKind.Command, "compose-author-lexical-entry")!;
        Assert.Contains("inflectional affix can name the inflection classes its form attaches to", entry.Description,
            StringComparison.Ordinal);
        Assert.Contains("compose-edit-derivational-affix-restriction", entry.Description, StringComparison.Ordinal);
        Assert.Contains("Empty lists, repeated ids", entryPage, StringComparison.Ordinal);

        var alternate = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, "compose-author-alternate-form"));
        var alternatePage = catalog.GetHelpPage(HelpEntryKind.Command, "compose-author-alternate-form")!;
        Assert.InRange(alternate.Title.Length, 1, 30);
        Assert.Contains("own environments", alternate.Description, StringComparison.Ordinal);
        Assert.Contains("none are copied", alternatePage, StringComparison.Ordinal);
        Assert.Contains("placement", alternatePage, StringComparison.Ordinal);
    }

    [Fact]
    public void AllomorphHelpExplainsSharedReferencesAndElsewhereOrder()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        var condition = catalog.GetHelpPage(HelpEntryKind.Command, "compose-edit-allomorph-condition")!;
        Assert.Contains("every other user keeps its reference", condition, StringComparison.Ordinal);
        Assert.Contains("ordered list", condition, StringComparison.Ordinal);
        var order = catalog.GetHelpPage(HelpEntryKind.Command, "order-allomorphs")!;
        Assert.Contains("Earlier matching alternate forms take precedence", order, StringComparison.Ordinal);
        Assert.Contains("elsewhere fallback", order, StringComparison.Ordinal);
        Assert.Contains("lexeme form", order, StringComparison.Ordinal);
    }

    [Fact]
    public void AssessHelpDescribesPerWordComparisonEvidenceAndAvailability()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var page = catalog.GetHelpPage(HelpEntryKind.Command, "assess")!;

        foreach (var text in new[] { "headline", "qualification", "comparison", "meaningCode", "availability",
            "Available", "RecordedGradesOnly", "Unavailable", "matched analysis identities", "individual opinions" })
            Assert.Contains(text, page, StringComparison.Ordinal);
        Assert.Contains("incomplete search", page, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingLocaleUsesEnglishMetadataAndHelpPages()
    {
        var english = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var spanish = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("es-MX"));
        var guideKind = HelpEntryKind.Guide;

        Assert.Equal("es", spanish.Locale);
        Assert.Equal(
            english.Find(HelpEntryKind.Command, "assess")?.Title,
            spanish.Find(HelpEntryKind.Command, "assess")?.Title);
        Assert.StartsWith("https://motif-docs.pages.dev/es/", spanish.Find(HelpEntryKind.Command, "assess")!.Url);
        Assert.Equal(
            english.GetHelpPage(HelpEntryKind.Command, "assess"),
            spanish.GetHelpPage(HelpEntryKind.Command, "assess"));
        Assert.Equal(
            english.Find(guideKind, "agents/start-here")?.Title,
            spanish.Find(guideKind, "agents/start-here")?.Title);
        Assert.Equal(
            english.Find(guideKind, "agents/start-here")?.Description,
            spanish.Find(guideKind, "agents/start-here")?.Description);
        Assert.Equal(
            english.GetHelpPage(guideKind, "agents/start-here"),
            spanish.GetHelpPage(guideKind, "agents/start-here"));
        Assert.Equal(
            HelpCatalog.SiteRoot + "/es/guide/agents/start-here/",
            spanish.Find(guideKind, "agents/start-here")?.Url);
    }

    private static string Normalize(string value) =>
        Regex.Replace(value, @"[^\p{L}\p{N}]", string.Empty).ToUpperInvariant();

    [Fact]
    public void UrlsUseTheStableCommandAndTermRoutes()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        Assert.Equal(
            HelpCatalog.SiteRoot + "/reference/commands/config-show/",
            catalog.BuildUrl(HelpEntryKind.Command, "config show"));
        Assert.Equal(
            HelpCatalog.SiteRoot + "/reference/terms/default-selection/",
            catalog.BuildUrl(HelpEntryKind.Term, "default-selection"));
        Assert.Equal(
            HelpCatalog.SiteRoot + "/es/learn/",
            HelpCatalog.BuildUrl("es", HelpEntryKind.Guide, "learn/index"));
    }

    [Fact]
    public void GuideCatalogKeepsHierarchicalCodesAndDerivesMetadataFromMarkdown()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var guideKind = HelpEntryKind.Guide;
        var proposals = Assert.IsType<HelpEntry>(catalog.Find(guideKind, "proposals"));
        var agent = Assert.IsType<HelpEntry>(catalog.Find(guideKind, "agents/start-here"));
        var learnIndex = Assert.IsType<HelpEntry>(catalog.Find(guideKind, "learn/index"));

        Assert.Equal("Proposals", proposals.Title);
        Assert.StartsWith("A Proposal is a set of changes", proposals.Description, StringComparison.Ordinal);
        Assert.StartsWith("# Proposals", proposals.HelpPage, StringComparison.Ordinal);
        Assert.Equal("agents/start-here", agent.Slug);
        Assert.Equal(
            HelpCatalog.SiteRoot + "/guide/agents/start-here/",
            agent.Url);
        Assert.Equal("learn/index", learnIndex.Slug);
        Assert.Equal("https://motif-docs.pages.dev/learn/", learnIndex.Url);
        Assert.Contains("# Help the parser work with your language", learnIndex.HelpPage, StringComparison.Ordinal);
        Assert.Equal(
            catalog.Entries.Count,
            catalog.Entries.Select(entry => (entry.Kind, entry.Code)).Distinct().Count());
    }

    [Fact]
    public void LearnGuidesKeepLanguageEducationWithoutMotifAuthoredParserAdvice()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var modelling = catalog.GetHelpPage(
            HelpEntryKind.Guide, "learn/modelling-a-grammar-the-parser-can-use");
        var parser = catalog.GetHelpPage(HelpEntryKind.Guide, "learn/what-the-parser-knows");

        Assert.DoesNotContain("cannot fully use", modelling, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("first phoneme set", modelling, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("A slot with no usable affix disappears", modelling, StringComparison.Ordinal);
        Assert.DoesNotContain("reports inflectional affixes that have no slot", modelling,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("does not yet run some things FieldWorks lets you model", modelling,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("silently repair a rule", parser, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("## Allomorph order", modelling, StringComparison.Ordinal);
        Assert.Contains("Features, their values, and inflection classes link by reference, not by name:",
            modelling, StringComparison.Ordinal);
        Assert.Contains("capture a new Baseline", modelling, StringComparison.Ordinal);
    }

    [Fact]
    public void PartialGuideTranslationsFallBackToEnglishForEachMissingField()
    {
        var englishPages = new[]
        {
            new KeyValuePair<string, string>("overview", "# Overview\n\nEnglish summary.\n\nEnglish body."),
            new KeyValuePair<string, string>("agents/start-here", "# Agent guide\n\nEnglish agent summary.\n\nEnglish body."),
            new KeyValuePair<string, string>("learn/index", "# Learn\n\nEnglish index summary.\n\nEnglish body."),
        };
        var localizedPages = new[]
        {
            new KeyValuePair<string, string>("overview", "Resumen localizado.\n\nCuerpo traducido."),
            new KeyValuePair<string, string>("agents/start-here", "# Guía del agente\n\n## Secciones"),
        };

        var entries = HelpCatalog.BuildGuideEntries("es", englishPages, localizedPages);
        var overview = Assert.Single(entries, entry => entry.Code == "overview");
        var agent = Assert.Single(entries, entry => entry.Code == "agents/start-here");
        var learnIndex = Assert.Single(entries, entry => entry.Code == "learn/index");

        Assert.Equal("Overview", overview.Title);
        Assert.Equal("Resumen localizado.", overview.Description);
        Assert.Equal("Resumen localizado.\n\nCuerpo traducido.", overview.HelpPage);
        Assert.Equal("Guía del agente", agent.Title);
        Assert.Equal("English agent summary.", agent.Description);
        Assert.Equal("# Guía del agente\n\n## Secciones", agent.HelpPage);
        Assert.Equal("Learn", learnIndex.Title);
        Assert.Equal("English index summary.", learnIndex.Description);
        Assert.Contains("English body", learnIndex.HelpPage, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateGuideCodesAreRejected()
    {
        var duplicatePages = new[]
        {
            new KeyValuePair<string, string>("agents/start-here", "# Agent guide\n\nAgent summary."),
            new KeyValuePair<string, string>("agents/start-here", "# Duplicate\n\nDuplicate summary."),
        };

        Assert.Throws<InvalidDataException>(() =>
            HelpCatalog.BuildGuideEntries("en", duplicatePages, Array.Empty<KeyValuePair<string, string>>()));
    }

    [Fact]
    public void GuideLinksValidateHierarchyEscapingAndUnknownTargets()
    {
        var entries = new[]
        {
            new HelpEntry(HelpEntryKind.Command, "config show", "config-show", "Config", "", "test", null, ""),
            new HelpEntry(HelpEntryKind.Guide, "agents/start-here", "agents/start-here", "Agent guide", "", "test", null, ""),
            new HelpEntry(
                HelpEntryKind.Guide,
                "overview",
                "overview",
                "Overview",
                "",
                "test",
                "[Agent guide](guide:agents/start-here) [Config](cmd:config%20show) [Missing](guide:missing)",
                ""),
        };

        var error = Assert.Single(HelpCatalog.ValidateLinks(entries));

        Assert.Equal("guide 'overview' links to missing guide 'missing'.", error);
    }

    [Fact]
    public void CommandsJsonKeepsItsEntriesSortedByOrdinalCommandName()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        var path = Path.Combine(repositoryRoot, "src", "SIL.Motif.Help", "Content", "en", "commands.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var names = document.RootElement.EnumerateObject().Select(property => property.Name).ToList();

        Assert.Equal(names.Order(StringComparer.Ordinal), names);
    }

    [Fact]
    public void EveryDottedRefusalHelpKeyExistsInRefusalCatalog()
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "SIL.Motif.Help", "Content", "en", "refusals.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var keys = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();

        // Non-dotted entries are Help templates (job-wait-* and composer-no-match*), not catalog codes.
        static bool IsRefusalCodeKey(string key) => key.Contains('.', StringComparison.Ordinal);

        var nonDotted = keys.Where(key => !IsRefusalCodeKey(key)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            [
                "composer-no-match",
                "composer-no-match-next",
                "composer-no-match-no-subject",
                "draft-saved-follow-up-failed",
                "job-wait-cleanup",
                "job-wait-ended",
                "job-wait-ended-cancelled",
                "job-wait-failed",
                "job-wait-unconfirmed",
            ],
            nonDotted);

        var missing = keys.Where(IsRefusalCodeKey)
            .Where(key => !RefusalCatalog.Specs.ContainsKey(key))
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryRefusalSpecWithNextStepHasAWhyInHelpCatalog()
    {
        var help = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var missing = RefusalCatalog.Specs.Values
            .Where(spec => spec.Next is not null && string.IsNullOrWhiteSpace(help.RefusalWhy(spec.Code)))
            .Select(spec => spec.Code)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0, "Refusal specs with Next missing why in en/refusals.json:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void APageBodyIsNotReadUntilItIsAskedFor()
    {
        var reads = 0;
        var entry = new HelpEntry(HelpEntryKind.Command, "a", "a", "A", "", "test", () => { reads++; return "body"; }, "", null, null, null, null);

        Assert.Equal(0, reads);
        Assert.Equal("body", entry.HelpPage);
        Assert.Equal("body", entry.HelpPage);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void EntriesWithTheSamePageAreEqualWhetherOrNotThePageWasRead()
    {
        var lazy = new HelpEntry(HelpEntryKind.Command, "a", "a", "A", "", "test", () => "body", "", null, null, null, null);
        var eager = new HelpEntry(HelpEntryKind.Command, "a", "a", "A", "", "test", "body", "");

        Assert.Equal(eager, lazy);
        Assert.Equal(eager.GetHashCode(), lazy.GetHashCode());
    }

    [Fact]
    public void ManyThreadsFirstReadingAPageSeeItWhole()
    {
        for (var round = 0; round < 200; round++)
        {
            var reads = 0;
            var entry = new HelpEntry(HelpEntryKind.Command, "a", "a", "A", "", "test", () => { Interlocked.Increment(ref reads); return new string('x', 1000); }, "", null, null, null, null);
            var seen = new string?[16];
            System.Threading.Tasks.Parallel.For(0, seen.Length, i => seen[i] = entry.HelpPage);

            Assert.All(seen, page => Assert.Equal(1000, page?.Length));
            Assert.Equal(1, reads);
        }
    }

    [Fact]
    public void TheGuideIndexIsWhatTheGuidePagesProduceNow()
    {
        var path = Path.Combine(FindRepositoryRoot(), HelpCatalog.GuideIndexPath.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(
            File.ReadAllText(path).ReplaceLineEndings("\n") == HelpCatalog.RenderGuideIndex(),
            "A Help Guide page changed without its index; run `dotnet run --project src/SIL.Motif.Generator -- emit` and commit the result.");
    }

    private static string FindRepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Motif.sln")))
            root = root.Parent;
        return root?.FullName ?? throw new InvalidOperationException("Could not find Motif.sln.");
    }

    [Fact]
    public void OnlyAPersonClaimsMatchExplicitPersonOnlyCommandsOrRefusals()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        var onlyAPerson = new Regex(@"only a person", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var onlyAPersonCanApply = new Regex(@"only a person can apply", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Non-HumanOnly commands that restrict part or all of the action to a person.
        var documentedRestrictions = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["compose-edit-analysis-decision"] =
            [
                RefusalCodes.ComposeApprovePersonOnly,
                RefusalCodes.ComposeSpellingPersonOnly,
                RefusalCodes.AnalysisDecisionPromotePersonOnly,
            ],
            ["compose-delete-text"] = [RefusalCodes.ApplyTextDeleteNeedsPerson],
            ["guide pattern retire"] = [RefusalCodes.GuidePatternApprovedPersonOnly],
            ["remove-pending-change"] = [RefusalCodes.AgentHumanOnly],
            ["config show"] = [],
            ["proposal comment edit"] = [],
            ["proposal comment delete"] = [],
        };

        foreach (var entry in catalog.Entries.Where(entry => entry.Kind == HelpEntryKind.Command))
        {
            var text = (entry.Description ?? "") + "\n" + (entry.HelpPage ?? "");
            Assert.False(onlyAPersonCanApply.IsMatch(text),
                $"'{entry.Code}' still claims 'only a person can Apply'; an agent may Apply through the normal gate.");

            if (!onlyAPerson.IsMatch(text)) continue;

            var descriptor = CommandCatalog.Find(entry.Code);
            if (descriptor?.Agent == AgentClass.HumanOnly) continue;

            Assert.True(documentedRestrictions.TryGetValue(entry.Code, out var codes),
                $"'{entry.Code}' mentions 'only a person' without being AgentClass.HumanOnly or in documentedRestrictions.");
            foreach (var code in codes)
            {
                Assert.True(RefusalCatalog.Specs.ContainsKey(code), $"Unknown refusal code '{code}' for '{entry.Code}'.");
                Assert.Contains(code, text, StringComparison.Ordinal);
            }
        }

        foreach (var applyCode in new[] { "apply --proposal", "apply --all-pending" })
        {
            var apply = Assert.IsType<HelpEntry>(catalog.Find(HelpEntryKind.Command, applyCode));
            Assert.Contains(RefusalCodes.ApplyPersonApprovalsNeedPerson, apply.Description, StringComparison.Ordinal);
            Assert.Contains("Trial", apply.Description, StringComparison.Ordinal);
            Assert.Contains("declared expectations", apply.Description, StringComparison.Ordinal);
            Assert.Contains("Grammar Guide section", apply.Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryIndexedGuideTitleHeadsItsPage()
    {
        var guides = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en")).Entries
            .Where(entry => entry.Kind == HelpEntryKind.Guide).ToArray();

        Assert.NotEmpty(guides);
        Assert.All(guides, guide => Assert.Contains("# " + guide.Title, guide.HelpPage));
    }

    [Fact]
    public void LoadDefersRefusalsAndSubjectsUntilFirstRead()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));

        Assert.False(catalog.TermsLoaded);
        Assert.False(catalog.RefusalWhyLoaded);
        Assert.False(catalog.SubjectsLoaded);
        Assert.NotNull(catalog.Find(HelpEntryKind.Command, "open"));
        Assert.NotEmpty(catalog.Commands);
        Assert.NotEmpty(catalog.Guides);
        Assert.False(catalog.TermsLoaded);
        Assert.False(catalog.RefusalWhyLoaded);
        Assert.False(catalog.SubjectsLoaded);

        Assert.NotNull(catalog.Find(HelpEntryKind.Term, "proposal"));
        Assert.True(catalog.TermsLoaded);
        Assert.False(catalog.RefusalWhyLoaded);
        Assert.False(catalog.SubjectsLoaded);

        Assert.NotNull(catalog.RefusalWhy(RefusalCodes.BaselineMissing));
        Assert.True(catalog.RefusalWhyLoaded);
        Assert.False(catalog.SubjectsLoaded);

        Assert.NotEmpty(catalog.Subjects);
        Assert.True(catalog.SubjectsLoaded);
    }

    [Fact]
    public void EveryComposerRouteStartsWithACliCommand()
    {
        var routed = ComposerCatalog.Descriptors.Where(descriptor => descriptor.CliRoute is not null).ToArray();
        Assert.NotEmpty(routed);
        Assert.All(routed, descriptor => Assert.Contains(CommandCatalog.CliCommands,
            command => (descriptor.CliRoute + " ").StartsWith(command.Cli!.Verb + " ", StringComparison.Ordinal)));
    }

    [Fact]
    public void ComposerDescriptorBuildsJsonSchemaLazily()
    {
        var definition = SIL.Motif.Commands.ComposerDefinitions.All.First();
        var descriptor = new ComposerDescriptor(definition);

        Assert.False(descriptor.SchemaCreated);
        _ = descriptor.Verb;
        _ = descriptor.FieldNames;
        Assert.False(descriptor.SchemaCreated);

        var schema = descriptor.Schema();
        Assert.True(descriptor.SchemaCreated);
        Assert.Equal("object", schema["type"]?.GetValue<string>());
    }

    [Fact]
    public void OpenFastPathMatchesCatalogDescriptor()
    {
        var open = Assert.IsType<CommandDescriptor>(CommandCatalog.Find("open"));
        Assert.Equal(CommandSurface.Released, open.Surface);
        Assert.Equal(AgentClass.Draft, open.Agent);
        Assert.Equal("path", open.Cli?.PositionalArgument);
        Assert.Equal(["delete-saved-results", "json"], CliFlagCheck.DeclaredFlags("open"));
        Assert.Equal(1, CliPositionalArity.MaxFor("open"));
    }

    [Fact]
    public void ProjectOpenCommandDoesNotCallProposalCommandsOrOperationBootstrap()
    {
        var method = typeof(SIL.Motif.Commands.ProjectOpenCommand).GetMethod(nameof(SIL.Motif.Commands.ProjectOpenCommand.Open))!;
        var body = method.GetMethodBody()!;
        Assert.NotNull(body);
        var references = typeof(SIL.Motif.Commands.ProjectOpenCommand).Module.GetTypes()
            .Where(t => t == typeof(SIL.Motif.Commands.ProjectOpenCommand))
            .SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetMethodBody()?.GetILAsByteArray() is { } il ? ReadMemberTokens(m.Module, il) : [])
            .ToArray();

        Assert.DoesNotContain(references, name =>
            name.Contains("ProposalCommands", StringComparison.Ordinal) ||
            name.Contains("OperationRegistryBootstrap", StringComparison.Ordinal));
    }

    private static IEnumerable<string> ReadMemberTokens(System.Reflection.Module module, byte[] il)
    {
        for (var i = 0; i < il.Length; i++)
        {
            var op = il[i];
            if (op is 0x28 or 0x6F or 0x73 or 0x7E or 0x7F or 0x80 && i + 4 < il.Length)
            {
                var token = BitConverter.ToInt32(il, i + 1);
                string? name = null;
                try
                {
                    if (module.ResolveMember(token) is { } member)
                        name = (member.DeclaringType?.FullName ?? "") + "." + member.Name;
                }
                catch (Exception ex) when (ex is ArgumentException or BadImageFormatException or InvalidOperationException or NotSupportedException)
                {
                    // Ignore non-member tokens inside raw operand bytes.
                }
                if (name is not null) yield return name;
            }
        }
    }

    [Fact]
    public void EveryComposerInProposalCommandsDraftComposersIsATypedDescriptor()
    {
        var typed = ComposerCatalog.Descriptors.Select(d => d.Verb).Order(StringComparer.Ordinal).ToArray();
        var actual = SIL.Motif.Commands.ProposalCommands.DraftComposers.Keys
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(actual, typed);
        Assert.Same(ComposerCatalog.Descriptors, SIL.Motif.Commands.ProposalCommands.ComposerDescriptors);
        foreach (var verb in new[] { "compose", "compose-author-text", "compose-author-phoneme", "compose-author-affix-process", "compose-edit-analysis-decision", "open" })
            Assert.Equal(SIL.Motif.Commands.ProposalCommands.CitesGuideSections(verb), ComposerCatalog.CitesGuideSections(verb));
    }

    [Fact]
    public void CommandsChangeFitHelpersHaveNoModuleInitializers()
    {
        foreach (var typeName in new[] { "SIL.Motif.Commands.SourceApprovalFit", "SIL.Motif.Commands.SourceChangeFit" })
        {
            var type = typeof(CommandCatalog).Assembly.GetType(typeName, throwOnError: true)!;
            var methods = type.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            Assert.DoesNotContain(methods, method =>
                method.GetCustomAttributes(typeof(System.Runtime.CompilerServices.ModuleInitializerAttribute), false).Length > 0);
        }
    }

    [Fact]
    public void ToExceptionFeaturesHelpStatesOverwriteBehaviourInPanGloss()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        foreach (var verb in new[] { "compose-add-exception-features", "compose-edit-derivational-affix-restriction" })
        {
            var page = catalog.Find(HelpEntryKind.Command, verb)!.HelpPage!;
            Assert.Contains("replaces", page, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PanGloss", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OutPathHelpDistinguishesMcpConfinementFromCliAutonomous()
    {
        var catalog = HelpCatalog.Load(System.Globalization.CultureInfo.GetCultureInfo("en"));
        foreach (var verb in new[] { "show", "explain", "project copy", "project publish", "project export", "record export" })
        {
            var page = catalog.Find(HelpEntryKind.Command, verb)!.HelpPage!;
            Assert.Contains("MCP caller", page, StringComparison.Ordinal);
            Assert.Contains("--autonomous", page, StringComparison.Ordinal);
            Assert.Contains("operating system permits", page, StringComparison.Ordinal);
        }
    }
}
