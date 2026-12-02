using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class GrammarReadNullAllomorphTextTests
{
    private static string Render(string form, string kind)
    {
        var lexeme = new GrammarFormRead("form/one", form, "qaa", kind, "suffix", "type/one", [], [], null);
        var entry = new GrammarLexicalEntryRead("entry/one", form, "suffix", "type/one", lexeme, [], []);
        return GrammarReadTextRenderer.Render(new GrammarReadResponse(GrammarReadKind.lexical_entry, 1, 10, [entry]));
    }

    [Fact]
    public void ANullAffixAllomorphIsShownAsANullAllomorph() =>
        Assert.Contains("Lexeme form: ∅ (null allomorph) (qaa)", Render("∅", "MoAffixAllomorph"), StringComparison.Ordinal);

    [Fact]
    public void AStemFormOfTheSameTextIsShownPlainly() =>
        Assert.DoesNotContain("null allomorph", Render("∅", "MoStemAllomorph"), StringComparison.Ordinal);
}

public sealed class GrammarReadAffixTemplateTextTests
{
    [Fact]
    public void ATemplateRendersItsSlotsInOrderWithTheirAffixes()
    {
        var affix = new GrammarSlotAffixRead("entry/one", "ni-", "prefix", "msa/one", null);
        var template = new GrammarAffixTemplateRead("tpl/one", "VerbFinite", null, true,
            [new GrammarAffixSlotRead("slot/one", "Subject", false, [affix])],
            [new GrammarAffixSlotRead("slot/two", "Tense", true, [])]);

        var text = GrammarReadTextRenderer.Render(new GrammarReadResponse(GrammarReadKind.affix_template, 1, 10, [template]));

        Assert.Contains("VerbFinite  tpl/one  final", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("Prefix slot: Subject", StringComparison.Ordinal) < text.IndexOf("Suffix slot: Tense", StringComparison.Ordinal));
        Assert.Contains("Affix: ni-  entry/one  msa msa/one", text, StringComparison.Ordinal);
    }
}

public sealed class FormInflectionClassTextTests
{
    [Fact]
    public void GrammarReadSaysNoInflectionClassForAnUnrestrictedAffixFormAndNamesTheClassesOfARestrictedOne()
    {
        var restricted = new GrammarFormRead("form/one", "ka", "qaa", "MoAffixAllomorph", "suffix", "type/one", [],
            [new GrammarNamedObjectRead("class/one", "ClassOne")], null);
        var free = new GrammarFormRead("form/two", "ga", "qaa", "MoAffixAllomorph", "suffix", "type/one", [], [], null);
        var entry = new GrammarLexicalEntryRead("entry/one", "ka", "suffix", "type/one", restricted, [], [free]);

        var text = GrammarReadTextRenderer.Render(new GrammarReadResponse(GrammarReadKind.lexical_entry, 1, 10, [entry]));

        Assert.Contains("Inflection classes: ClassOne  class/one", text, StringComparison.Ordinal);
        Assert.Contains("Inflection classes: no inflection class", text, StringComparison.Ordinal);
    }

    [Fact]
    public void LexiconFindDetailListsEachAllomorphsClassesOrNoInflectionClass()
    {
        JsonObject Allomorph(string id, params string[] classes) => new()
        {
            ["id"] = id, ["kind"] = "MoAffixAllomorph", ["forms"] = new JsonObject { ["qaa"] = id },
            ["environments"] = new JsonArray(), ["stemName"] = null,
            ["inflectionClasses"] = new JsonArray(classes.Select(name => (JsonNode)new JsonObject { ["id"] = "c", ["name"] = name }).ToArray()),
        };
        var entry = new JsonObject
        {
            ["id"] = "e1", ["headword"] = "h", ["morphType"] = "suffix", ["lexemeForm"] = "f", ["alternateForms"] = new JsonArray(),
            ["stemInflectionClasses"] = new JsonArray(), ["categories"] = new JsonArray(), ["senses"] = new JsonArray(),
            ["allomorphs"] = new JsonArray(Allomorph("a1", "ClassOne"), Allomorph("a2")),
        };
        var page = new JsonObject { ["showing"] = "1 of 1", ["entries"] = new JsonArray(entry) };

        var text = SIL.Motif.Cli.LexiconFindCli.RenderPage(page);

        Assert.Contains("inflection classes ClassOne", text, StringComparison.Ordinal);
        Assert.Contains("inflection classes no inflection class", text, StringComparison.Ordinal);
    }
}
