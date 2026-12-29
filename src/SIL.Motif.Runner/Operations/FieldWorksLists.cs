using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// The two lists Motif's Texts need, made as FieldWorks makes them when a project has none: Genres with the settings,
/// entries and ids of a new FieldWorks project, and Text Markup Tags with the entries LibLCM's
/// <c>GetDefaultTextTagList</c> makes. Every id is fixed, so a Dry Run and its Apply, and two installations, make the
/// same objects.
/// </summary>
internal static class FieldWorksLists
{
    private sealed record Item(string Id, string? Parent, string Name, string Abbreviation, string Description);

    private static readonly Guid GenresGuid = new("c06b099c-ea5e-11de-890c-0013722f8dec");

    private static readonly Guid TagsGuid = new("c1af47dc-ea5e-11de-8e34-0013722f8dec");

    private static readonly Item[] Genres =
    [
        new("c076f554-ea5e-11de-9793-0013722f8dec", null,
            "Monologue", "mnlg",
            "A text with a single participant, typically a narrator addressing an audience"),
        new("c082e102-ea5e-11de-92f2-0013722f8dec", "c076f554-ea5e-11de-9793-0013722f8dec",
            "Narrative", "nar",
            "An account of events, a text that describes or projects a contingent succession of actions"),
        new("c08c6a60-ea5e-11de-9483-0013722f8dec", "c082e102-ea5e-11de-92f2-0013722f8dec",
            "History", "his",
            "An account of real events"),
        new("c0985618-ea5e-11de-831e-0013722f8dec", "c082e102-ea5e-11de-92f2-0013722f8dec",
            "Fiction", "fict",
            "An account of invented events"),
        new("c0a441c6-ea5e-11de-9275-0013722f8dec", "c082e102-ea5e-11de-92f2-0013722f8dec",
            "Traditional Narrative", "tr. nar",
            "A traditional account of events of unknown historicity"),
        new("c0adcb24-ea5e-11de-8861-0013722f8dec", "c082e102-ea5e-11de-92f2-0013722f8dec",
            "Prophecy", "proph",
            "An account of events that are projected to happen at a later time, typically involving a " +
            "supernatural agency"),
        new("c0b9b6d2-ea5e-11de-8619-0013722f8dec", "c076f554-ea5e-11de-9793-0013722f8dec",
            "Procedure", "proc",
            "A text that describes or explains a process"),
        new("c0c5a28a-ea5e-11de-906a-0013722f8dec", "c0b9b6d2-ea5e-11de-8619-0013722f8dec",
            "Descriptive Procedure", "desc. proc",
            "Describes how something was done"),
        new("c0cf2be8-ea5e-11de-804e-0013722f8dec", "c0b9b6d2-ea5e-11de-8619-0013722f8dec",
            "Prescriptive Procedure", "pres. proc",
            "Gives instructions about how to do something"),
        new("c0db1796-ea5e-11de-910f-0013722f8dec", "c076f554-ea5e-11de-9793-0013722f8dec",
            "Behavioral Text", "beh. txt",
            "A text that motivates or describes behavior without a framework of contingent succession"),
        new("c0e7034e-ea5e-11de-9cb4-0013722f8dec", "c0db1796-ea5e-11de-910f-0013722f8dec",
            "Hortatory Text", "hor. txt",
            "A text intended to motivate the audience to do something or to act or to believe in a particular " +
            "way; a.k.a. Motivational Text"),
        new("c0f08cac-ea5e-11de-9107-0013722f8dec", "c0db1796-ea5e-11de-910f-0013722f8dec",
            "Normative Text", "norm. txt",
            "A text intended to express the norms of a society for the purpose of motivating someone to " +
            "conform to those norms"),
        new("c0fc785a-ea5e-11de-8bdb-0013722f8dec", "c0db1796-ea5e-11de-910f-0013722f8dec",
            "Promissory Text", "pro. txt",
            "A text in which the originator promises to do something or to act or to believe in a particular " +
            "way"),
        new("c1086412-ea5e-11de-88a0-0013722f8dec", "c0db1796-ea5e-11de-910f-0013722f8dec",
            "Behavioral Description", "beh. desc",
            "A text, such as a Eulogy, that describes the accomplishments of a person without a contingent " +
            "succession of actions"),
        new("c1144fc0-ea5e-11de-97be-0013722f8dec", "c076f554-ea5e-11de-9793-0013722f8dec",
            "Exposition", "expo",
            "A text that explains something other than a behavior, a process or a succession of events; " +
            "typically it explains facts or ideas"),
        new("c11dd91e-ea5e-11de-9f41-0013722f8dec", "c1144fc0-ea5e-11de-97be-0013722f8dec",
            "Projection", "proj",
            "A text dealing with projected facts or planned status (not a proposal for action, which would be " +
            "Hortatory; not focusing on human or divine agency, which would be Prophecy)"),
        new("c129c4cc-ea5e-11de-8f6c-0013722f8dec", "c1144fc0-ea5e-11de-97be-0013722f8dec",
            "Descriptive Exposition", "desc. expo",
            "Exposition that describes an object, location or situation in static terms"),
        new("c135b084-ea5e-11de-8702-0013722f8dec", "c1144fc0-ea5e-11de-97be-0013722f8dec",
            "Didactic Exposition", "did. expo",
            "Exposition specifically intended for teaching another person about a body of facts"),
        new("c13f39e2-ea5e-11de-9645-0013722f8dec", null,
            "Dialogue", "dia",
            "Literal speech between individuals or quoted text that uses quotation formulas (typically using " +
            "the verb 'to say')"),
        new("c14b2590-ea5e-11de-85fc-0013722f8dec", "c13f39e2-ea5e-11de-9645-0013722f8dec",
            "Conversation", "conv",
            "Dialogue involving mutual cooperation between the speakers"),
        new("c1571148-ea5e-11de-8fe4-0013722f8dec", "c13f39e2-ea5e-11de-9645-0013722f8dec",
            "Verbal Conflict", "verb. confl",
            "Dialogue in which the speakers resist mutual resolution of one or more propositions"),
        new("c1609a9c-ea5e-11de-8247-0013722f8dec", "c13f39e2-ea5e-11de-9645-0013722f8dec",
            "Negotiation", "neg",
            "Dialogue in which a speaker seeks to obtain a benefit from the other speaker"),
        new("c16c8654-ea5e-11de-867b-0013722f8dec", "c13f39e2-ea5e-11de-9645-0013722f8dec",
            "Drama", "dram",
            "Acted out speech or quoted text that does not use quotation formulas"),
        new("c1787202-ea5e-11de-95b1-0013722f8dec", null,
            "Word List", "wd. lst",
            "A list of words used for language research or documentation"),
        new("c181fb60-ea5e-11de-9e08-0013722f8dec", "c1787202-ea5e-11de-95b1-0013722f8dec",
            "Paradigm", "para",
            "A list of well-formed words, typically arranged according to inflection"),
        new("c18de718-ea5e-11de-937a-0013722f8dec", "c1787202-ea5e-11de-95b1-0013722f8dec",
            "Ill-formed Words", "ill. wds",
            "A list of words that are not well-formed in the language, e.g. an anti-paradigm or list of " +
            "common misspellings"),
        new("c199d2c6-ea5e-11de-9810-0013722f8dec", null,
            "Metrical Category", "met. cat",
            "Genre according to metrical form (versus content)"),
        new("d686fc68-ea5e-11de-8f7f-0013722f8dec", "c199d2c6-ea5e-11de-9810-0013722f8dec",
            "Prose", "pros",
            "Non-metrical arrangement of the text, typically using the grammar of ordinary speech"),
        new("c1a35c24-ea5e-11de-8988-0013722f8dec", "c199d2c6-ea5e-11de-9810-0013722f8dec",
            "Poetry", "poet",
            "Metrical arrangement of the text, typically employing rules for rhyme and rhythm"),
    ];

    private static readonly (string Name, Guid Id, (string Name, Guid Id)[] Tags)[] DefaultTags =
    [
        ("RRG Semantics", new("5d0c3a71-9b24-4f6e-8a1d-2e7b60c94f13"),
        [
            ("ACTOR", new("b7e2914c-06d8-4a35-9c4f-81a3d5e07b62")),
            ("NON-MACROROLE", new("3a9f58d0-c417-4be2-a6b9-f05d2c87e194")),
            ("UNDERGOER", new("e61b07a4-7d59-42c8-bf30-49c8a1d6235e")),
        ]),
        ("Syntax", new("92c4e6f8-1a7b-4d03-85e2-6b0f3c9d47a1"),
        [
            ("Noun Phrase", new("0fd38b65-e2a9-47c1-9d16-a74e50c2b8f3")),
            ("Verb Phrase", new("c84a1d2e-5f90-4b7a-83c5-1e6d9f04a27b")),
            ("Adjective Phrase", new("76b5e09f-3c1d-4e84-b2a0-d98f4153ce6a")),
        ]),
    ];

    /// <summary>The project's Genres list, made with a new project's entries when it has none.</summary>
    public static ICmPossibilityList EnsureGenres(LcmCache cache)
    {
        if (cache.LangProject.GenreListOA is { } held) return held;
        var ws = cache.WritingSystemFactory.GetWsFromStr("en") is var english and > 0 ? english : cache.DefaultAnalWs;
        var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().CreateUnowned(GenresGuid, "Genres", ws);
        cache.LangProject.GenreListOA = list;
        list.Name.set_String(ws, "Genres");
        list.Abbreviation.set_String(ws, "gnrs");
        list.Description.set_String(ws, TsStringUtils.MakeString(
            "This list holds genre by which interlinear texts can be classified.", ws));
        list.Depth = 127;
        list.IsSorted = true;
        list.ItemClsid = CmPossibilityTags.kClassId;
        list.WsSelector = WritingSystemServices.kwsAnals;
        var made = new Dictionary<string, ICmPossibility>(StringComparer.Ordinal);
        foreach (var item in Genres)
        {
            var id = new Guid(item.Id);
            var genre = item.Parent is null
                ? cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(id, list)
                : cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(id, made[item.Parent]);
            genre.Name.set_String(ws, item.Name);
            genre.Abbreviation.set_String(ws, item.Abbreviation);
            genre.Description.set_String(ws, TsStringUtils.MakeString(item.Description, ws));
            made[item.Id] = genre;
        }
        return list;
    }

    /// <summary>Whether the project's Text Markup Tags list is missing or has no entry.</summary>
    public static bool LacksTags(LcmCache cache) => cache.LangProject.TextMarkupTagsOA is not { PossibilitiesOS.Count: > 0 };

    /// <summary>The project's Text Markup Tags list, filled with the default tags when it is missing or empty.</summary>
    public static ICmPossibilityList EnsureTags(LcmCache cache)
    {
        if (!LacksTags(cache)) return cache.LangProject.TextMarkupTagsOA;
        var ws = cache.DefaultAnalWs;
        var list = cache.LangProject.TextMarkupTagsOA;
        if (list is null)
        {
            list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().CreateUnowned(TagsGuid, "Text Markup Tags", ws);
            cache.LangProject.TextMarkupTagsOA = list;
        }
        ICmPossibility Named(ICmPossibility possibility, string name)
        {
            possibility.Name.set_String(ws, TsStringUtils.MakeString(name, ws));
            possibility.Abbreviation.set_String(ws, TsStringUtils.MakeString(name, ws));
            return possibility;
        }
        foreach (var group in DefaultTags)
        {
            var parent = Named(cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(group.Id, list), group.Name);
            foreach (var tag in group.Tags)
                Named(cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(tag.Id, parent), tag.Name);
        }
        return list;
    }
}
