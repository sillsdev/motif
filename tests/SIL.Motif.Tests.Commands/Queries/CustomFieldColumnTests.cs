using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Application;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>FieldWorks custom fields of entries and senses read as <c>custom:&lt;name&gt;</c> columns.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class CustomFieldColumnTests(PristineProjectFixture pristine)
{
    private readonly string _file = pristine.CopyProjectFile();
    private static readonly GenDate SeenOn = new(GenDate.PrecisionType.Before, 3, 0, 2020, true);
    private Guid _first, _second, _bare;

    private void Seed(bool clash = false)
    {
        var loader = new FwDataProjectLoader();
        using var cacheLease = ProjectApplyLease.TryAcquire(_file)!;
        using var cache = loader.LoadCacheForWrite(_file, cacheLease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var possibility = metadata.GetClassId("CmPossibility");
            var list = cache.LangProject.LexDbOA.PublicationTypesOA;
            metadata.AddCustomField("LexEntry", "Noun Class", CellarPropertyType.String, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Root West", CellarPropertyType.Unicode, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Tone Level", CellarPropertyType.Integer, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Checked", CellarPropertyType.Boolean, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Gender", CellarPropertyType.ReferenceAtomic, possibility, string.Empty, 0, list.Guid);
            metadata.AddCustomField("LexEntry", "Tags", CellarPropertyType.ReferenceCollection, possibility, string.Empty, 0, list.Guid);
            metadata.AddCustomField("LexEntry", "Long Note", CellarPropertyType.OwningAtomic, metadata.GetClassId("StText"), string.Empty, 0, Guid.Empty);
            if (clash) metadata.AddCustomField("LexEntry", "Noun-Class", CellarPropertyType.Unicode, 0, string.Empty, 0, Guid.Empty);
            var french = cache.ServiceLocator.WritingSystemManager.GetOrSet("fr", out var fr) ? fr : fr;
            metadata.AddCustomField("LexEntry", "Gloss Note", CellarPropertyType.MultiUnicode, 0, string.Empty, WritingSystemServices.kwsAnal, Guid.Empty);
            metadata.AddCustomField("LexEntry", "French Note", CellarPropertyType.MultiUnicode, 0, string.Empty, french.Handle, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Seen On", CellarPropertyType.GenDate, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Stamp", CellarPropertyType.Time, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Dial", CellarPropertyType.Unicode, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexEntry", "Dialect", CellarPropertyType.Unicode, 0, string.Empty, 0, Guid.Empty);
            metadata.AddCustomField("LexSense", "Sense Note", CellarPropertyType.String, 0, string.Empty, 0, Guid.Empty);

            ICmPossibility Item(string name)
            {
                var item = services.GetInstance<ICmPossibilityFactory>().Create();
                list.PossibilitiesOS.Add(item);
                item.Name.set_String(cache.DefaultAnalWs, name);
                return item;
            }
            var feminine = Item("feminine");
            var red = Item("red");
            var blue = Item("blue");
            ILexEntry Entry(string form)
            {
                var entry = services.GetInstance<ILexEntryFactory>().Create();
                var allomorph = services.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.LexemeFormOA = allomorph;
                allomorph.Form.set_String(cache.DefaultVernWs, form);
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, "g" + form);
                return entry;
            }
            var data = (ISilDataAccessManaged)cache.DomainDataByFlid;
            int Flid(string cls, string name) => metadata.GetFieldId(cls, name, false);
            var one = Entry("kolo");
            var two = Entry("mabe");
            _bare = Entry("zzz").Guid;
            _first = one.Guid;
            _second = two.Guid;
            data.SetString(one.Hvo, Flid("LexEntry", "Noun Class"), TsStringUtils.MakeString("class 7", cache.DefaultVernWs));
            data.SetUnicode(one.Hvo, Flid("LexEntry", "Root West"), "kol", 3);
            data.SetInt(one.Hvo, Flid("LexEntry", "Tone Level"), 3);
            data.SetBoolean(one.Hvo, Flid("LexEntry", "Checked"), true);
            data.SetObjProp(one.Hvo, Flid("LexEntry", "Gender"), feminine.Hvo);
            data.Replace(one.Hvo, Flid("LexEntry", "Tags"), 0, 0, [red.Hvo, blue.Hvo], 2);
            var gloss = metadata.GetFieldId("LexEntry", "Gloss Note", false);
            var frenchNote = metadata.GetFieldId("LexEntry", "French Note", false);
            data.get_MultiStringProp(one.Hvo, gloss).set_String(french.Handle, TsStringUtils.MakeString("note fr", french.Handle));
            data.get_MultiStringProp(one.Hvo, gloss).set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("note en", cache.DefaultAnalWs));
            data.get_MultiStringProp(one.Hvo, frenchNote).set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("en text", cache.DefaultAnalWs));
            data.get_MultiStringProp(one.Hvo, frenchNote).set_String(french.Handle, TsStringUtils.MakeString("fr text", french.Handle));
            data.SetGenDate(one.Hvo, Flid("LexEntry", "Seen On"), SeenOn);
            data.SetDateTime(one.Hvo, Flid("LexEntry", "Stamp"), new DateTime(2020, 3, 4, 5, 6, 7, DateTimeKind.Utc));
            data.SetUnicode(one.Hvo, Flid("LexEntry", "Dial"), "d", 1);
            data.SetUnicode(one.Hvo, Flid("LexEntry", "Dialect"), "dd", 2);
            data.SetString(one.SensesOS[0].Hvo, Flid("LexSense", "Sense Note"), TsStringUtils.MakeString("sn", cache.DefaultVernWs));
            data.SetString(two.Hvo, Flid("LexEntry", "Noun Class"), TsStringUtils.MakeString("class 1", cache.DefaultVernWs));
            data.SetInt(two.Hvo, Flid("LexEntry", "Tone Level"), 10);
        });
        loader.Save(cache);
    }

    private JsonObject Read(string subject, string? where = null, string? select = null, string? group = null)
    {
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, subject, "file:" + _file, where, select, group, Limit: 200), TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static string Id(Guid guid) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value;

    [Fact]
    public void CustomFieldsOfEveryReadableTypeAreColumnsNamedInColumnSpelling()
    {
        Seed();
        var answer = Read("entries", "id is " + Id(_first),
            "id,custom:noun-class,custom:root-west,custom:tone-level,custom:checked,custom:gender,custom:tags");
        var row = answer["rows"]![0]!.AsObject();
        Assert.Equal("class 7", row["custom:nounClass"]!.GetValue<string>());
        Assert.Equal("kol", row["custom:rootWest"]!.GetValue<string>());
        Assert.Equal(3, row["custom:toneLevel"]!.GetValue<int>());
        Assert.True(row["custom:checked"]!.GetValue<bool>());
        Assert.Equal("feminine", row["custom:gender"]!.GetValue<string>());
        Assert.Equal(["blue", "red"], row["custom:tags"]!.AsArray().Select(item => item!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CustomColumnsFilterGroupAndCompare()
    {
        Seed();
        string[] Ids(JsonObject answer) => [.. answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];
        Assert.Equal([Id(_first)], Ids(Read("entries", "custom:Noun-Class is \"class 7\"")));
        Assert.Equal([Id(_second)], Ids(Read("entries", "custom:tone-level > 5")));
        Assert.Equal([Id(_first)], Ids(Read("entries", "custom:tags has red")));
        Assert.Equal([Id(_first)], Ids(Read("entries", "custom:gender is feminine")));
        Assert.Contains(Id(_bare), Ids(Read("entries", "custom:noun-class missing")));
        var groups = Read("entries", "custom:noun-class exists", null, "custom:noun-class")["groups"]!.AsArray();
        Assert.Equal(["class 1", "class 7"], groups.Select(group => group!["custom:nounClass"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SensesReadTheirOwnCustomFields()
    {
        Seed();
        var rows = Read("senses", "custom:sense-note is sn", "id,gloss,custom:sense-note")["rows"]!.AsArray();
        Assert.Equal("sn", Assert.Single(rows)!["custom:senseNote"]!.GetValue<string>());
        var refused = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "senses", "file:" + _file, "custom:noun-class is x"), TestActors.Person);
        Assert.False(refused.Succeeded);
    }

    [Fact]
    public void AnUnknownCustomFieldIsRefusedListingTheProjectsOnes()
    {
        Seed();
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "custom:nope is x"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Equal("query.invalid", outcome.Refusal!.Code);
        Assert.Contains("custom:tone-level", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("custom:tone-level", outcome.Refusal.Facts!["allowed"], StringComparison.Ordinal);
        Assert.Contains("custom:sense-note", SubjectQueryCommand.Run(new SubjectQueryRequest(null, "senses", "file:" + _file, "custom:nope is x"), TestActors.Person).Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AFieldItCannotReadIsRefusedWithTheReason()
    {
        Seed();
        var owning = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "custom:long-note exists"), TestActors.Person);
        Assert.False(owning.Succeeded);
        Assert.Contains("owns objects", owning.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoFieldsSpellingOneColumnAreRefusedNamingBoth()
    {
        Seed(clash: true);
        var outcome = SubjectQueryCommand.Run(new SubjectQueryRequest(null, "entries", "file:" + _file, "custom:noun-class exists"), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("spells the same column", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiStringsReadTheFieldsOwnWritingSystemSelector()
    {
        Seed();
        var row = Read("entries", "id is " + Id(_first), "id,custom:gloss-note,custom:french-note")["rows"]![0]!.AsObject();
        Assert.Equal("note en", row["custom:glossNote"]!.GetValue<string>());
        Assert.Equal("fr text", row["custom:frenchNote"]!.GetValue<string>());
    }

    [Fact]
    public void DatesReadAsLcmRendersThemAndTimesAsUtcIso()
    {
        Seed();
        var row = Read("entries", "id is " + Id(_first), "id,custom:seen-on,custom:stamp")["rows"]![0]!.AsObject();
        Assert.Equal(SeenOn.ToLongString(), row["custom:seenOn"]!.GetValue<string>());
        Assert.Contains("2020", row["custom:seenOn"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("2020-03-04T05:06:07Z", row["custom:stamp"]!.GetValue<string>());
        Assert.Null(Read("entries", "id is " + Id(_second), "id,custom:seen-on")["rows"]![0]!["custom:seenOn"]);
    }

    [Fact]
    public void RespellingRewritesWholeColumnNamesOutsideLiterals()
    {
        Seed();
        string[] Ids(JsonObject answer) => [.. answer["rows"]!.AsArray().Select(row => row!["id"]!.GetValue<string>())];
        Assert.Equal([Id(_first)], Ids(Read("entries", "custom:Dial is d and custom:DIALECT is dd")));
        Assert.Empty(Ids(Read("entries", "custom:Noun-Class is \"custom:Noun-Class\"")));
    }
}
