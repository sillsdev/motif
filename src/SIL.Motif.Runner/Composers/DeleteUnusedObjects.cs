using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Deletes one item of the Exception Features list that nothing uses. FieldWorks path: Grammar, Exception Features,
/// select the item, Delete (the Lists editor for <c>MorphologicalData.ProdRestrictOA</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="Feature">Canonical id of the exception feature.</param>
/// <param name="ExpectedName">The name the feature must still carry, in any writing system.</param>
public sealed record DeleteExceptionFeatureIntent(CanonicalId Feature, string ExpectedName);

/// <summary>
/// Deletes one phonological environment that nothing uses. FieldWorks path: Grammar, Phonology, Environments,
/// select the environment, Delete (<c>IPhPhonData.EnvironmentsOS</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="Environment">Canonical id of the environment.</param>
/// <param name="ExpectedText">The environment's current string such as <c>/ _ [C]</c>, or its name.</param>
public sealed record DeleteEnvironmentIntent(CanonicalId Environment, string ExpectedText);

/// <summary>
/// Deletes one natural class that nothing uses. FieldWorks path: Grammar, Phonology, Natural Classes, select the class,
/// Delete (<c>IPhPhonData.NaturalClassesOS</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="NaturalClass">Canonical id of the natural class.</param>
/// <param name="ExpectedName">The name the class must still carry, in any writing system.</param>
public sealed record DeleteNaturalClassIntent(CanonicalId NaturalClass, string ExpectedName);

/// <summary>
/// Deletes one inflection class that nothing uses and that has no subclass. FieldWorks path: Grammar, Category Browser or
/// Inflection Classes, select the class, Delete (<c>IPartOfSpeech.InflectionClassesOC</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="InflectionClass">Canonical id of the inflection class.</param>
/// <param name="ExpectedName">The name the class must still carry, in any writing system.</param>
public sealed record DeleteInflectionClassIntent(CanonicalId InflectionClass, string ExpectedName);

/// <summary>
/// Deletes one Note of a Text Segment. FieldWorks path: Texts &amp; Words, Interlinear Text, the Free Translation and
/// Note lines of a segment, clear the Note (<c>ISegment.NotesOS</c>, the objects <c>compose-edit-text-notes</c> sets).
/// </summary>
/// <param name="Note">Canonical id of the Note.</param>
/// <param name="ExpectedText">The Note's current text, in any writing system.</param>
public sealed record DeleteTextSegmentNoteIntent(CanonicalId Note, string ExpectedText);

/// <summary>
/// Deletes one closed morphosyntactic inflection feature (and its symbolic values) that nothing uses. FieldWorks path:
/// Grammar, Features, select the feature, Delete (<c>MsFeatureSystem.FeaturesOC</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="Feature">Canonical id of the closed inflection feature.</param>
/// <param name="ExpectedName">The name the feature must still carry, in any writing system.</param>
public sealed record DeleteInflectionFeatureIntent(CanonicalId Feature, string ExpectedName);

/// <summary>
/// Deletes one symbolic value of a closed morphosyntactic inflection feature that nothing uses. FieldWorks path:
/// Grammar, Features, select the value, Delete (<c>FsClosedFeature.ValuesOC</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="Value">Canonical id of the symbolic feature value.</param>
/// <param name="ExpectedName">The name the value must still carry, in any writing system.</param>
public sealed record DeleteInflectionFeatureValueIntent(CanonicalId Value, string ExpectedName);

/// <summary>
/// Deletes one closed phonological feature (and its symbolic values) that nothing uses. FieldWorks path:
/// Grammar, Phonology, Phonological Features, select the feature, Delete (<c>PhFeatureSystem.FeaturesOC</c>, LibLCM <c>ICmObject.Delete</c>).
/// </summary>
/// <param name="Feature">Canonical id of the closed phonological feature.</param>
/// <param name="ExpectedName">The name the feature must still carry, in any writing system.</param>
public sealed record DeletePhonologicalFeatureIntent(CanonicalId Feature, string ExpectedName);

/// <summary>Parses the closed JSON intents for the unused-object deletions.</summary>
public static class DeleteUnusedObjectsIntentParser
{
    /// <summary>Reads <c>{ "feature", "expectedName" }</c>.</summary>
    public static DeleteExceptionFeatureIntent ParseExceptionFeature(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteExceptionFeature", "feature", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "feature"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }

    /// <summary>Reads <c>{ "environment", "expectedText" }</c>.</summary>
    public static DeleteEnvironmentIntent ParseEnvironment(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteEnvironment", "environment", "expectedText");
        return new(SoundSystemIntentParsing.Id(authored, "environment"),
            SoundSystemIntentParsing.Text(authored, "expectedText"));
    }

    /// <summary>Reads <c>{ "naturalClass", "expectedName" }</c>.</summary>
    public static DeleteNaturalClassIntent ParseNaturalClass(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteNaturalClass", "naturalClass", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "naturalClass"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }

    /// <summary>Reads <c>{ "inflectionClass", "expectedName" }</c>.</summary>
    public static DeleteInflectionClassIntent ParseInflectionClass(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteInflectionClass", "inflectionClass", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "inflectionClass"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }

    /// <summary>Reads <c>{ "note", "expectedText" }</c>.</summary>
    public static DeleteTextSegmentNoteIntent ParseTextSegmentNote(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteTextSegmentNote", "note", "expectedText");
        return new(SoundSystemIntentParsing.Id(authored, "note"), SoundSystemIntentParsing.Text(authored, "expectedText"));
    }

    /// <summary>Reads <c>{ "feature", "expectedName" }</c>.</summary>
    public static DeleteInflectionFeatureIntent ParseInflectionFeature(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteInflectionFeature", "feature", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "feature"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }

    /// <summary>Reads <c>{ "value", "expectedName" }</c>.</summary>
    public static DeleteInflectionFeatureValueIntent ParseInflectionFeatureValue(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteInflectionFeatureValue", "value", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "value"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }

    /// <summary>Reads <c>{ "feature", "expectedName" }</c>.</summary>
    public static DeletePhonologicalFeatureIntent ParsePhonologicalFeature(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeletePhonologicalFeature", "feature", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "feature"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }
}

/// <summary>
/// Builds the deletions after a stale-name guard and a check that nothing refers to the object. A refusal names
/// each referrer. Nothing is reassigned or cascaded.
/// </summary>
public static class DeleteUnusedObjectsComposer
{
    private static OperationEnvelope Delete(string kind, CanonicalId target, string construct) =>
        new(CanonicalId.Mint(), kind, target: target, after: JsonSerializer.SerializeToElement(new { }),
            rationale: $"Authored by the {construct} composer: nothing refers to the object.");

    private static void RequireMatch(string construct, CanonicalId id, string expected, IEnumerable<string?> actual, string what)
    {
        var values = actual.Where(text => !string.IsNullOrEmpty(text)).Select(text => text!).ToArray();
        var wanted = expected.Normalize(System.Text.NormalizationForm.FormC);
        if (values.Any(value => string.Equals(value.Normalize(System.Text.NormalizationForm.FormC), wanted, StringComparison.Ordinal))) return;
        throw new InvalidOperationException(
            $"'{construct}': '{id.Value}' has {what} {(values.Length == 0 ? "(empty)" : string.Join(" / ", values.Select(v => $"'{v}'")))}, not '{expected}'.");
    }

    private static IEnumerable<string?> Alternatives(IMultiAccessorBase field) =>
        field.AvailableWritingSystemIds.Select(ws => field.get_String(ws).Text);

    /// <summary>Returns the deletion, or throws on a stale name or an exception feature something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildExceptionFeature(LcmCache cache, DeleteExceptionFeatureIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteExceptionFeature";
        var feature = ReferenceFieldLowering.Resolve<ICmPossibility>(cache, intent.Feature, construct);
        RequireMatch(construct, intent.Feature, intent.ExpectedName, Alternatives(feature.Name), "the name");
        UnusedObjects.RequireUnusedExceptionFeature(cache, feature, intent.Feature, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteExceptionFeature, intent.Feature, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale string or an environment something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildEnvironment(LcmCache cache, DeleteEnvironmentIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteEnvironment";
        var environment = ReferenceFieldLowering.Resolve<IPhEnvironment>(cache, intent.Environment, construct);
        RequireMatch(construct, intent.Environment, intent.ExpectedText,
            Alternatives(environment.Name).Append(environment.StringRepresentation?.Text), "the name or string");
        UnusedObjects.RequireUnusedEnvironment(environment, intent.Environment, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteEnvironment, intent.Environment, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale name or a natural class something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildNaturalClass(LcmCache cache, DeleteNaturalClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteNaturalClass";
        var naturalClass = ReferenceFieldLowering.Resolve<IPhNaturalClass>(cache, intent.NaturalClass, construct);
        RequireMatch(construct, intent.NaturalClass, intent.ExpectedName, Alternatives(naturalClass.Name), "the name");
        UnusedObjects.RequireUnusedNaturalClass(cache, naturalClass, intent.NaturalClass, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteNaturalClass, intent.NaturalClass, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale name, a subclass, or an inflection class something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildInflectionClass(LcmCache cache, DeleteInflectionClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteInflectionClass";
        var inflectionClass = ReferenceFieldLowering.Resolve<IMoInflClass>(cache, intent.InflectionClass, construct);
        RequireMatch(construct, intent.InflectionClass, intent.ExpectedName, Alternatives(inflectionClass.Name), "the name");
        UnusedObjects.RequireUnusedInflectionClass(inflectionClass, intent.InflectionClass, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteInflectionClass, intent.InflectionClass, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale text or a target that is not a Segment's Note.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildTextSegmentNote(LcmCache cache, DeleteTextSegmentNoteIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteTextSegmentNote";
        var note = ReferenceFieldLowering.Resolve<INote>(cache, intent.Note, construct);
        UnusedObjects.RequireSegmentNote(note, intent.Note, construct);
        RequireMatch(construct, intent.Note, intent.ExpectedText, Alternatives(note.Content), "the text");
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteTextSegmentNote, intent.Note, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale name or an inflection feature (or value) something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildInflectionFeature(LcmCache cache, DeleteInflectionFeatureIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteInflectionFeature";
        var feature = ReferenceFieldLowering.Resolve<IFsClosedFeature>(cache, intent.Feature, construct);
        RequireMatch(construct, intent.Feature, intent.ExpectedName, Alternatives(feature.Name), "the name");
        UnusedObjects.RequireUnusedInflectionFeature(cache, feature, intent.Feature, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteInflectionFeature, intent.Feature, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale name, last remaining value, or a feature value something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildInflectionFeatureValue(LcmCache cache, DeleteInflectionFeatureValueIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeleteInflectionFeatureValue";
        var value = ReferenceFieldLowering.Resolve<IFsSymFeatVal>(cache, intent.Value, construct);
        RequireMatch(construct, intent.Value, intent.ExpectedName, Alternatives(value.Name), "the name");
        UnusedObjects.RequireUnusedInflectionFeatureValue(cache, value, intent.Value, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue, intent.Value, construct)];
    }

    /// <summary>Returns the deletion, or throws on a stale name or a phonological feature (or value) something still uses.</summary>
    public static IReadOnlyList<OperationEnvelope> BuildPhonologicalFeature(LcmCache cache, DeletePhonologicalFeatureIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        const string construct = "DeletePhonologicalFeature";
        var feature = ReferenceFieldLowering.Resolve<IFsClosedFeature>(cache, intent.Feature, construct);
        RequireMatch(construct, intent.Feature, intent.ExpectedName, Alternatives(feature.Name), "the name");
        UnusedObjects.RequireUnusedPhonologicalFeature(cache, feature, intent.Feature, construct);
        return [Delete(UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature, intent.Feature, construct)];
    }
}
